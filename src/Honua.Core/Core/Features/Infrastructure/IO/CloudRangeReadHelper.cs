// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.IO;

public readonly record struct BoundedRangeReadOptions(
    int MaxLength,
    long? ContentLengthHint,
    string ProviderLabel);

public static class CloudRangeReadHelper
{
    private const int DefaultBufferSize = 8192;
    private const int MaxInitialCapacity = 65536;

    public static long ValidateRange(long offset, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        if (offset > long.MaxValue - (length - 1))
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Range offset and length overflow Int64.");
        }

        return offset + length - 1;
    }

    public static async Task<MemoryStream> ReadBoundedAsync(
        Stream content,
        BoundedRangeReadOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxLength);

        var initialCapacity = options.ContentLengthHint is > 0 and <= int.MaxValue
            ? (int)Math.Min(options.ContentLengthHint.Value, options.MaxLength)
            : Math.Min(options.MaxLength, MaxInitialCapacity);
        var stream = new MemoryStream(initialCapacity);
        try
        {
            await CopyBoundedAsync(new BoundedStreamCopy(content, stream, options), cancellationToken)
                .ConfigureAwait(false);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private readonly record struct BoundedStreamCopy(
        Stream Content,
        MemoryStream Target,
        BoundedRangeReadOptions Options);

    private static async Task CopyBoundedAsync(
        BoundedStreamCopy copy,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[Math.Min(DefaultBufferSize, copy.Options.MaxLength)];
        var total = 0;
        while (true)
        {
            var read = await copy.Content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            if (read > copy.Options.MaxLength - total)
            {
                throw new InvalidDataException($"{copy.Options.ProviderLabel} range response exceeded the requested length.");
            }

            copy.Target.Write(buffer, 0, read);
            total += read;
        }
    }
}

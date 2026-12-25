// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;

namespace Honua.Core.Features.Migration.Services;

// Responses come from operator-supplied sources, so an unbounded read of one large document could exhaust memory.
internal static class MigrationHttpContentReader
{
    public const long DefaultMaxResponseBytes = 64L * 1024 * 1024;

    public static async Task<string> ReadStringWithLimitAsync(
        HttpResponseMessage response,
        long maxBytes,
        CancellationToken cancellationToken,
        TimeSpan? idleTimeout = null)
    {
        ThrowIfDeclaredLengthExceeds(response, maxBytes);
        var rawStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var stream = idleTimeout is { } limit && limit > TimeSpan.Zero && limit != Timeout.InfiniteTimeSpan
            ? new IdleTimeoutReadStream(rawStream, limit)
            : rawStream;
        await using (stream.ConfigureAwait(false))
        {
            using var buffered = new MemoryStream();
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (buffered.Length + read > maxBytes)
                    {
                        throw new HttpRequestException(
                            $"Migration source response exceeded the {maxBytes}-byte limit.");
                    }

                    buffered.Write(buffer, 0, read);
                }
            }
            catch (IOException ex)
            {
                // Importers report a failed source request as HttpRequestException; a body that stops early is one too.
                throw new HttpRequestException("The migration source closed the connection before the response was complete.", ex);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return DecodeString(buffered, response.Content.Headers.ContentType?.CharSet);
        }
    }

    private static void ThrowIfDeclaredLengthExceeds(HttpResponseMessage response, long maxBytes)
    {
        if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
        {
            throw new HttpRequestException(
                $"Migration source response declares {declared} bytes, exceeding the {maxBytes}-byte limit.");
        }
    }

    private static string DecodeString(MemoryStream buffered, string? charSet)
    {
        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charSet))
        {
            try
            {
                encoding = Encoding.GetEncoding(charSet.Trim('"'));
            }
            catch (ArgumentException)
            {
                // Unknown charset advertised by the source; fall back to UTF-8.
            }
        }

        var text = encoding.GetString(buffered.GetBuffer(), 0, (int)buffered.Length);

        // Strip a byte-order mark so XML/JSON parsers that reject U+FEFF keep working,
        // matching HttpContent.ReadAsStringAsync semantics.
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;

namespace Honua.Core.Features.Migration.Services;

internal readonly struct MigrationContentReadLimits
{
    public required long MaxBytes { get; init; }
    public TimeSpan? IdleTimeout { get; init; }
    public TimeProvider? TimeProvider { get; init; }
}

// Responses come from operator-supplied sources, so an unbounded read of one large document could exhaust memory.
internal static class MigrationHttpContentReader
{
    public const long DefaultMaxResponseBytes = 64L * 1024 * 1024;

    public static Task<string> ReadStringWithLimitAsync(
        HttpResponseMessage response,
        long maxBytes,
        CancellationToken cancellationToken)
        => ReadStringWithLimitAsync(
            response,
            new MigrationContentReadLimits { MaxBytes = maxBytes },
            cancellationToken);

    public static async Task<string> ReadStringWithLimitAsync(
        HttpResponseMessage response,
        MigrationContentReadLimits limits,
        CancellationToken cancellationToken)
    {
        ThrowIfDeclaredLengthExceeds(response, limits.MaxBytes);
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var options = new ContentReadOptions(limits.MaxBytes, response.Content.Headers.ContentType?.CharSet);
        await using (stream.ConfigureAwait(false))
        {
            if (limits.IdleTimeout is { } limit && limit > TimeSpan.Zero && limit != Timeout.InfiniteTimeSpan)
            {
                await using var timed = new IdleTimeoutReadStream(stream, limit, limits.TimeProvider);
                return await ReadStringCoreAsync(timed, options, cancellationToken).ConfigureAwait(false);
            }

            return await ReadStringCoreAsync(stream, options, cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly record struct ContentReadOptions(long MaxBytes, string? CharSet);

    private static async Task<string> ReadStringCoreAsync(
        Stream stream,
        ContentReadOptions options,
        CancellationToken cancellationToken)
    {
        using var buffered = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffered.Length + read > options.MaxBytes)
                {
                    throw new HttpRequestException(
                        $"Migration source response exceeded the {options.MaxBytes}-byte limit.");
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

        return DecodeString(buffered, options.CharSet);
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

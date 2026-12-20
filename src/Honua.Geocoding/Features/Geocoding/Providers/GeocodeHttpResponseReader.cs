// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Geocoding.Features.Geocoding.Domain;

namespace Honua.Geocoding.Features.Geocoding.Providers;

internal static class GeocodeHttpResponseReader
{
    internal const int MaxResponseBytes = 4 * 1024 * 1024;
    private const int ReadBufferSize = 8192;

    internal static async Task<string> ReadStringWithLimitAsync(
        HttpResponseMessage response,
        string providerName,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is { } declared && declared > MaxResponseBytes)
        {
            throw TooLarge(providerName);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[ReadBufferSize];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return DecodeString(buffer, response.Content.Headers.ContentType?.CharSet);
            }

            if (buffer.Length + read > MaxResponseBytes)
            {
                throw TooLarge(providerName);
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private static string DecodeString(MemoryStream buffer, string? charSet)
    {
        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charSet))
        {
            try
            {
                encoding = Encoding.GetEncoding(charSet.Trim().Trim('"'));
            }
            catch (ArgumentException)
            {
                // Unknown charset advertised by the provider; fall back to UTF-8.
            }
        }

        buffer.Position = 0;
        using var reader = new StreamReader(buffer, encoding, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private static GeocodeProviderException TooLarge(string providerName)
        => new($"Geocoding provider '{providerName}' response exceeded the {MaxResponseBytes}-byte limit.")
        {
            ProviderName = providerName,
            ErrorCode = GeocodeErrorCodes.ServiceUnavailable
        };
}

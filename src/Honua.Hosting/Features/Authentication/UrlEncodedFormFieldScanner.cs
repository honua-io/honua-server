// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Net;
using System.Text;
using Microsoft.Extensions.Primitives;

namespace Honua.Infrastructure.Authentication;

// Reads one field out of the start of an urlencoded body without holding the other fields in memory, so a
// credential can be found in a large form before the caller is authenticated. A field that is still open
// when the scan limit is reached is left out: a cut-off value is not the value the caller sent.
internal sealed class UrlEncodedFormFieldScanner
{
    private const int ReadBufferBytes = 16 * 1024;
    private const int MaxEncodedNameBytes = 64;
    private const int MaxEncodedValueBytes = 64 * 1024;
    // Two different values already make the field ambiguous, so later ones add nothing.
    private const int MaxDistinctValues = 2;

    private readonly string _fieldName;
    private readonly ArrayBufferWriter<byte> _encodedName = new(MaxEncodedNameBytes);
    private readonly ArrayBufferWriter<byte> _encodedValue = new();
    private readonly List<string> _distinctValues = [];
    private bool _readingValue;
    private bool _isRequestedField;

    private UrlEncodedFormFieldScanner(string fieldName) => _fieldName = fieldName;

    public static async Task<StringValues> ReadDistinctValuesAsync(
        Stream body,
        string fieldName,
        long maxScanBytes,
        CancellationToken cancellationToken)
    {
        var scanner = new UrlEncodedFormFieldScanner(fieldName);
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        try
        {
            var remaining = maxScanBytes;
            var reachedEnd = false;
            while (!reachedEnd && remaining > 0)
            {
                var read = await body
                    .ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken)
                    .ConfigureAwait(false);
                reachedEnd = read == 0;
                scanner.Scan(buffer.AsSpan(0, read));
                remaining -= read;
            }

            if (reachedEnd || await EndsHereAsync(body, buffer, cancellationToken).ConfigureAwait(false))
            {
                scanner.EndPair();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        return new StringValues([.. scanner._distinctValues]);
    }

    private static async ValueTask<bool> EndsHereAsync(Stream body, byte[] buffer, CancellationToken cancellationToken)
        => await body.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) == 0;

    private void Scan(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var delimiter = _readingValue ? bytes.IndexOf((byte)'&') : bytes.IndexOfAny((byte)'&', (byte)'=');
            Append(delimiter < 0 ? bytes : bytes[..delimiter]);
            if (delimiter < 0)
            {
                return;
            }

            if (bytes[delimiter] == (byte)'=')
            {
                BeginValue();
            }
            else
            {
                EndPair();
            }

            bytes = bytes[(delimiter + 1)..];
        }
    }

    private void Append(ReadOnlySpan<byte> encoded)
    {
        if (!_readingValue)
        {
            AppendUpTo(_encodedName, encoded, MaxEncodedNameBytes);
        }
        else if (_isRequestedField)
        {
            AppendUpTo(_encodedValue, encoded, MaxEncodedValueBytes);
        }
    }

    private static void AppendUpTo(ArrayBufferWriter<byte> target, ReadOnlySpan<byte> encoded, int maxBytes)
        => target.Write(encoded[..Math.Min(encoded.Length, maxBytes - target.WrittenCount)]);

    private void BeginValue()
    {
        _readingValue = true;
        _isRequestedField = string.Equals(Decode(_encodedName), _fieldName, StringComparison.OrdinalIgnoreCase);
    }

    private void EndPair()
    {
        if (!_readingValue)
        {
            BeginValue();
        }

        if (_isRequestedField && _distinctValues.Count < MaxDistinctValues)
        {
            var value = Decode(_encodedValue).Trim();
            if (!_distinctValues.Contains(value, StringComparer.Ordinal))
            {
                _distinctValues.Add(value);
            }
        }

        _encodedName.ResetWrittenCount();
        _encodedValue.ResetWrittenCount();
        _readingValue = false;
        _isRequestedField = false;
    }

    private static string Decode(ArrayBufferWriter<byte> encoded)
        => WebUtility.UrlDecode(Encoding.UTF8.GetString(encoded.WrittenSpan));
}

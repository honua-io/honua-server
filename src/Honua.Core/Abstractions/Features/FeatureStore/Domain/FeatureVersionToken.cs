// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Honua.Core.Features.FeatureStore.Domain;

public static class FeatureVersionToken
{
    private const int HashSize = 32;
    private const int Base64HashSize = 44;

    // Derives the caller-visible strong ETag from the feature's visible state so
    // unmasked ReadStateToken changes cannot leak hidden fields through HTTP ETags.
    public static string Compute(Feature feature)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", feature.Id);
            if (feature.Geometry is { Length: > 0 })
            {
                writer.WriteString("geometry", Convert.ToBase64String(feature.Geometry));
            }
            else
            {
                writer.WriteNull("geometry");
            }

            writer.WritePropertyName("attributes");
            // Provider projections materialize absent declared fields as null while edit
            // snapshots keep sparse attributes. Normalize only top-level absence and
            // preserve nested JSON null distinctions.
            var visibleAttributes = feature.Attributes.Where(static entry =>
                entry.Value is not null &&
                entry.Value is not JsonElement { ValueKind: JsonValueKind.Null });
            FeatureStateToken.WriteCanonicalObject(writer, visibleAttributes);
            writer.WriteEndObject();
        }

        return FormatStrongEntityTag(buffer.WrittenSpan);
    }

    private static string FormatStrongEntityTag(ReadOnlySpan<byte> data)
    {
        Span<byte> hashBytes = stackalloc byte[HashSize];
        if (!SHA256.TryHashData(data, hashBytes, out _))
        {
            throw new InvalidOperationException("Failed to compute SHA256 hash");
        }

        Span<char> etagChars = stackalloc char[Base64HashSize + 2];
        etagChars[0] = '"';
        if (!Convert.TryToBase64Chars(hashBytes, etagChars[1..], out var charsWritten))
        {
            throw new InvalidOperationException("Failed to encode hash as Base64");
        }

        while (charsWritten > 0 && etagChars[charsWritten] == '=')
        {
            charsWritten--;
        }

        etagChars[charsWritten + 1] = '"';
        return new string(etagChars[..(charsWritten + 2)]);
    }
}

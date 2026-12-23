// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.FeatureStore.Domain;

public static class FeatureVersionToken
{
    private const int HashSize = 32;
    private const int Base64HashSize = 44;

    // A number written out in this many digits is exact in a decimal; a longer or much smaller one would be
    // rounded, which hides a change, so it is hashed as the reader returned it.
    private const int ExactDecimalDigits = 28;

    // Some readers repeat the feature id under the published key's name and others do not, so a key that only
    // repeats it stays out of the token. A source table's own public id can differ from the row key and still counts.
    public static string Compute(Feature feature, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return Compute(WithExactDecimals(WithoutRepeatedId(feature, resource), resource), resource.HiddenSchemaFieldNames());
    }

    // One reader returns a decimal field as text and another as a number.
    private static Feature WithExactDecimals(Feature feature, MetadataV2Object resource)
    {
        var attributes = feature.Attributes;
        foreach (var field in resource.SchemaFields.Where(static field => field.Type == MetadataV2FieldType.Decimal))
        {
            if (attributes.TryGetValue(field.Name, out var value) && ReadExactDecimal(value) is { } number)
            {
                attributes = attributes.SetItem(field.Name, number.ToString("G29", CultureInfo.InvariantCulture));
            }
        }

        return feature with { Attributes = attributes };
    }

    private static decimal? ReadExactDecimal(object? value)
    {
        var text = value switch
        {
            string stored => stored,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            JsonElement { ValueKind: JsonValueKind.Number } element => element.GetRawText(),
            double or float or decimal or long or int => Convert.ToString(value, CultureInfo.InvariantCulture),
            _ => null
        };
        return text is not null
            && text.Count(char.IsAsciiDigit) <= ExactDecimalDigits
            && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && CountDecimalPlaces(text) <= ExactDecimalDigits
            ? number
            : null;
    }

    // Null for an exponent that decimal parsing accepts and an integer cannot hold.
    private static long? CountDecimalPlaces(string number)
    {
        var exponentAt = number.IndexOfAny(['e', 'E']);
        var mantissa = exponentAt < 0 ? number : number[..exponentAt];
        var pointAt = mantissa.IndexOf('.', StringComparison.Ordinal);
        var writtenPlaces = pointAt < 0 ? 0L : mantissa.Length - pointAt - 1;
        if (exponentAt < 0)
        {
            return writtenPlaces;
        }

        return int.TryParse(
            number.AsSpan(exponentAt + 1),
            NumberStyles.AllowLeadingSign | NumberStyles.AllowTrailingWhite,
            CultureInfo.InvariantCulture,
            out var exponent)
            ? writtenPlaces - exponent
            : null;
    }

    private static Feature WithoutRepeatedId(Feature feature, MetadataV2Object resource)
        => resource.FindDeclaredIntegerPrimaryIdField()?.Name is { } keyName
            && !keyName.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase)
            && feature.Attributes.TryGetValue(keyName, out var key)
            && RepeatsId(key, feature.Id)
                ? feature with { Attributes = feature.Attributes.Remove(keyName) }
                : feature;

    private static bool RepeatsId(object? key, long featureId) => key switch
    {
        long value => value == featureId,
        int value => value == featureId,
        JsonElement { ValueKind: JsonValueKind.Number } element => element.TryGetInt64(out var value) && value == featureId,
        _ => false
    };

    // Derives the caller-visible strong ETag from visible, non-hidden attributes so
    // unmasked ReadStateToken and hidden-field mutations cannot leak through HTTP ETags.
    public static string Compute(Feature feature, IReadOnlySet<string>? hiddenFields = null)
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
            var visibleAttributes = feature.Attributes.Where(entry =>
                !IsHiddenField(hiddenFields, entry.Key) &&
                entry.Value is not null &&
                entry.Value is not JsonElement { ValueKind: JsonValueKind.Null });
            FeatureStateToken.WriteCanonicalObject(writer, visibleAttributes);
            writer.WriteEndObject();
        }

        return FormatStrongEntityTag(buffer.WrittenSpan);
    }

    private static bool IsHiddenField(IReadOnlySet<string>? hiddenFields, string key)
    {
        if (hiddenFields is not { Count: > 0 })
        {
            return false;
        }

        if (hiddenFields.Contains(key))
        {
            return true;
        }

        if (hiddenFields is HashSet<string> hashSet &&
            ReferenceEquals(hashSet.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var hidden in hiddenFields)
        {
            if (string.Equals(hidden, key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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

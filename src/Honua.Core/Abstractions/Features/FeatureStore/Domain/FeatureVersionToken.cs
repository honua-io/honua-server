// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Honua.Core.Features.Edit;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.FeatureStore.Domain;

public static partial class FeatureVersionToken
{
    private const int HashSize = 32;
    private const int Base64HashSize = 44;

    // Some readers repeat the feature id under the published key's name and others do not, so a key that only
    // repeats it stays out of the token. A source table's own public id can differ from the row key and still counts.
    public static string Compute(Feature feature, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return Compute(WithExactDecimals(WithoutRepeatedId(feature, resource), resource), resource.HiddenSchemaFieldNames());
    }

    // One reader returns a decimal field as text and another as a number, including values beyond decimal range.
    private static Feature WithExactDecimals(Feature feature, MetadataV2Object resource)
    {
        var attributes = feature.Attributes;
        foreach (var field in resource.SchemaFields.Where(static field => field.Type == MetadataV2FieldType.Decimal))
        {
            if (attributes.TryGetValue(field.Name, out var value) && CanonicalizeDecimal(value) is { } canonical)
            {
                attributes = attributes.SetItem(field.Name, canonical);
            }
        }

        return feature with { Attributes = attributes };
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
            // Some readers project only declared schema fields while the managed table reader returns
            // raw JSONB; omitting reserved transport-only attributes keeps one ETag across protocols.
            // Provider projections materialize absent declared fields as null while edit snapshots keep
            // sparse attributes. Normalize only top-level absence and preserve nested JSON null distinctions.
            var visibleAttributes = feature.Attributes.Where(entry =>
                !FeatureMutationAttributes.IsReserved(entry.Key) &&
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

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Edit;

// Clients write back the representation they read. On update, editor-tracking values are dropped
// because the server stamps them, and a read-only value equal to the stored one is dropped because it
// is not a change. A changed read-only value is kept so attribute validation still refuses it.
public static class UpdateEchoes
{
    public static Dictionary<string, object?> Omit(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, object?> submitted,
        IReadOnlyDictionary<string, object?> stored)
    {
        var trackingFields = EditorTrackingFields.Names(resource.Editing).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in submitted)
        {
            var isEcho = trackingFields.Contains(name) ||
                (ReadOnlyField(resource, name) is { } field &&
                 (stored.TryGetValue(field.Name, out var storedValue) || stored.TryGetValue(name, out storedValue)) &&
                 AreEqual(Comparable(resource, field, value), Comparable(resource, field, storedValue)));
            if (!isEcho)
            {
                kept[name] = value;
            }
        }

        return kept;
    }

    private static MetadataV2Field? ReadOnlyField(MetadataV2Object resource, string name)
        => resource.SchemaFields.FirstOrDefault(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } field &&
           AttributeMutationPolicy.IsReadOnlyOnUpdate(resource, field)
            ? field
            : null;

    // UUID and temporal fields compare canonically so wire representation differences
    // (brace/case formatting or epoch milliseconds vs ISO 8601 text) do not count as a change.
    private static object? Comparable(MetadataV2Object resource, MetadataV2Field field, object? value)
    {
        var converted = value is JsonElement element ? JsonElementConverter.ConvertToObject(element) : value;
        var uuidValued = field.Type == MetadataV2FieldType.Uuid ||
            field.Name.Equals(resource.Editing?.GlobalIdField, StringComparison.OrdinalIgnoreCase);
        if (uuidValued && converted is string text && Guid.TryParse(text, out var uuid))
        {
            return uuid;
        }

        if (field.Type is MetadataV2FieldType.Date or MetadataV2FieldType.DateTime or MetadataV2FieldType.Time &&
            FeatureAttributeValidator.TryCanonicalizeTemporalValue(
                field.Type,
                converted,
                AttributeValidationProfile.GeoServices) is { } canonicalTemporal)
        {
            return canonicalTemporal;
        }

        return converted;
    }

    // Only scalar values are compared; a structured value is never treated as an unchanged echo.
    private static bool AreEqual(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (!IsScalar(left) || !IsScalar(right))
        {
            return false;
        }

        if (IsNumber(left) && IsNumber(right))
        {
            return NumbersEqual((IConvertible)left, (IConvertible)right);
        }

        return string.Equals(
            Convert.ToString(left, CultureInfo.InvariantCulture),
            Convert.ToString(right, CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    private static bool IsScalar(object value)
        => value is string or bool or Guid or DateTime or DateTimeOffset or DateOnly or TimeOnly || IsNumber(value);

    private static bool IsNumber(object value)
        => value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private static bool IsIntegral(object value)
        => value is byte or sbyte or short or ushort or int or uint or long or ulong;

    private static bool NumbersEqual(IConvertible left, IConvertible right)
        => IsIntegral(left) && IsIntegral(right)
            ? left.ToDecimal(CultureInfo.InvariantCulture) == right.ToDecimal(CultureInfo.InvariantCulture)
            : left.ToDouble(CultureInfo.InvariantCulture).CompareTo(right.ToDouble(CultureInfo.InvariantCulture)) == 0;
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Helpers;

namespace Honua.Infrastructure.GeoJson;

internal readonly record struct GeoJsonFeatureBuildOptions(
    IReadOnlySet<string>? ProjectedProperties = null,
    Func<long, object?>? IdFactory = null,
    bool IncludeObjectIdProperty = false,
    bool IncludeObjectIdAlias = false,
    bool IncludeAdditionalAttributes = false,
    bool ResolveIdFromProperties = false,
    GeoJsonFeatureBaseBuilder.PreparedSchema? Schema = null,
    IReadOnlySet<string>? ExcludedAdditionalProperties = null);

internal static partial class GeoJsonFeatureBaseBuilder
{
    internal static GeoJsonFeatureBase Create(
        Feature feature,
        MetadataV2Object resource,
        GeoJsonFeatureBuildOptions options = default)
        => CreateCore(
            feature.Id,
            feature.Attributes,
            resource,
            feature.Geometry != null,
            options);

    internal static GeoJsonFeatureBase Create(
        EncodedGeoJsonFeature feature,
        MetadataV2Object resource,
        GeoJsonFeatureBuildOptions options = default)
        => CreateCore(
            feature.Id,
            feature.Attributes,
            resource,
            !string.IsNullOrWhiteSpace(feature.GeometryGeoJson),
            options);

    private static GeoJsonFeatureBase CreateCore(
        long featureId,
        IReadOnlyDictionary<string, object?> attributes,
        MetadataV2Object resource,
        bool hasGeometry,
        GeoJsonFeatureBuildOptions options)
    {
        var schema = options.Schema ?? new PreparedSchema(resource, options.IncludeAdditionalAttributes);
        if (!ReferenceEquals(schema.Resource, resource) ||
            schema.IncludeAdditionalAttributes != options.IncludeAdditionalAttributes)
        {
            throw new ArgumentException("Prepared GeoJSON fields must belong to this resource and attribute policy.", nameof(options));
        }
        var objectIdFieldName = schema.ObjectIdFieldName;
        var properties = BuildProperties(featureId, attributes, schema, objectIdFieldName, options);
        var id = options.IdFactory?.Invoke(featureId)
            ?? (options.ResolveIdFromProperties
                ? ResolveId(properties, objectIdFieldName, featureId)
                : featureId);

        return GeoJsonFeatureBase.Create(id, properties, hasGeometry);
    }

    private static Dictionary<string, object?> BuildProperties(
        long featureId,
        IReadOnlyDictionary<string, object?> attributes,
        PreparedSchema schema,
        string objectIdFieldName,
        GeoJsonFeatureBuildOptions options)
    {
        var projectedProperties = options.ProjectedProperties;
        // Reserve only the declared values this feature/projection can supply.
        // Sparse rows and narrow projections must not allocate for the full schema.
        var capacity = Math.Min(schema.VisibleFields.Length, attributes.Count);
        if (projectedProperties is not null)
        {
            capacity = Math.Min(capacity, projectedProperties.Count);
        }
        var properties = new Dictionary<string, object?>(capacity, StringComparer.Ordinal);
        var shouldProjectAll = projectedProperties is null;
        var shouldIncludeObjectId = options.IncludeObjectIdProperty;

        var declaredAttributeFields = schema.DeclaredAttributeFields;
        var visibleAttributeFields = schema.VisibleAttributeFields;

        var source = new PropertySource(featureId, attributes, schema);
        foreach (var field in schema.VisibleFields)
        {
            if (IncludesProperty(field.Name, schema, options) &&
                ReadProperty(field.Name, source, options) is { } property)
            {
                properties[field.Name] = property.Value;
            }
        }

        if (declaredAttributeFields is not null && visibleAttributeFields is not null)
        {
            foreach (var (fieldName, value) in attributes)
            {
                if (fieldName.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase))
                {
                    if (shouldIncludeObjectId && !properties.ContainsKey(fieldName))
                    {
                        properties[fieldName] = options.ResolveIdFromProperties
                            ? UseCanonicalIdForNull(value, featureId)
                            : value ?? featureId;
                    }

                    continue;
                }

                if (ContainsKeyIgnoreCase(properties, fieldName) ||
                    options.ExcludedAdditionalProperties?.Contains(fieldName) == true)
                {
                    continue;
                }

                if (declaredAttributeFields.Contains(fieldName) && !visibleAttributeFields.Contains(fieldName))
                {
                    continue;
                }

                if (!shouldProjectAll && !projectedProperties!.Contains(fieldName))
                {
                    continue;
                }

                properties[fieldName] = CoerceProperty(fieldName, value, schema);
            }
        }

        if (shouldIncludeObjectId && !properties.ContainsKey(objectIdFieldName))
        {
            properties[objectIdFieldName] = featureId;
        }

        if (options.IncludeObjectIdAlias &&
            objectIdFieldName.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase) &&
            !properties.ContainsKey("OBJECTID") &&
            TryGetValueIgnoreCase(properties, objectIdFieldName, out var objectIdValue))
        {
            properties["OBJECTID"] = objectIdValue;
        }

        return properties;
    }

    private static string ResolveObjectIdFieldName(MetadataV2Object resource)
        => resource.FindPrimaryIdField()?.Name ?? "objectid";

    private static bool IsGeometryField(MetadataV2Field field)
        => field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography;

    // Normalize date/datetime field values to RFC 3339 for GeoJSON/OGC output.
    // Stored values arrive as epoch-millisecond longs (Esri applyEdits), numeric
    // strings, ISO strings (seeds), or CLR date types depending on the write
    // path; emit one consistent, schema-conformant representation. Non-date
    // fields and unparseable values pass through unchanged.
    internal static object? CoerceProperty(
        string fieldName,
        object? value,
        PreparedSchema schema)
    {
        if (value is null)
        {
            return null;
        }

        if (schema.DecimalFields.Contains(fieldName))
        {
            return CoerceDecimal(value);
        }

        if (schema.DateOnlyFields.Contains(fieldName))
        {
            return StoredTemporalValues.ToUtcInstant(value) is { } utc
                ? utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : value;
        }

        if (schema.DateTimeFields.Contains(fieldName))
        {
            return StoredTemporalValues.ToUtcInstant(value) is { } utc
                ? TemporalExtentHelpers.FormatOgcTemporalValue(utc)
                : value;
        }

        return value;
    }

    // Emits canonical decimal text as a raw JSON number so every digit survives; any other text
    // falls back to a double, and non-text values pass through.
    private static object CoerceDecimal(object value)
    {
        var text = value switch
        {
            string stringValue => stringValue,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        };
        if (text is null)
        {
            return value;
        }

        if (ExactAttributeValues.IsCanonicalDecimalText(text))
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }

        return ExactAttributeValues.ToFiniteDouble(text) ?? value;
    }

    private static object ResolveId(
        Dictionary<string, object?> properties,
        string objectIdFieldName,
        long featureId)
    {
        if (TryGetValueIgnoreCase(properties, objectIdFieldName, out var objectId))
        {
            return NormalizeIdValue(objectId) ?? featureId;
        }

        if (TryGetValueIgnoreCase(properties, "id", out var idValue))
        {
            return NormalizeIdValue(idValue) ?? featureId;
        }

        return featureId;
    }

    private static bool ContainsKeyIgnoreCase(
        Dictionary<string, object?> properties,
        string key)
        => properties.ContainsKey(key) || TryGetValueIgnoreCase(properties, key, out _);

    // Dictionary<,> rather than an interface: its struct enumerator is not boxed per lookup.
    private static bool TryGetValueIgnoreCase(
        Dictionary<string, object?> properties,
        string key,
        out object? value)
    {
        foreach (var (candidateKey, candidateValue) in properties)
        {
            if (candidateKey.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                value = candidateValue;
                return true;
            }
        }

        value = null;
        return false;
    }

    // Only callers whose feature id is read back from the identifier property (FeatureServer)
    // need a non-null identifier. OGC custom identifiers keep an explicit null distinct from missing.
    private static object UseCanonicalIdForNull(object? value, long featureId)
        => value is null or JsonElement { ValueKind: JsonValueKind.Null } ? featureId : value;

    private static object? NormalizeIdValue(object? value)
        => value switch
        {
            JsonElement jsonElement when jsonElement.ValueKind == JsonValueKind.Number =>
                jsonElement.TryGetInt64(out var longValue) ? (object)longValue : jsonElement.GetDouble(),
            JsonElement jsonElement when jsonElement.ValueKind == JsonValueKind.String =>
                jsonElement.GetString(),
            JsonElement jsonElement when jsonElement.ValueKind == JsonValueKind.True => true,
            JsonElement jsonElement when jsonElement.ValueKind == JsonValueKind.False => false,
            JsonElement jsonElement when jsonElement.ValueKind == JsonValueKind.Null => null,
            _ => value
        };
}

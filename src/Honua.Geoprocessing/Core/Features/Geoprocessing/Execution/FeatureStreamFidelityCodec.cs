// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Geoprocessing.Execution;

internal enum SpatialReferenceOrigin
{
    None,
    Producer,
}

internal readonly record struct DecodedFeatureLine(IFeature Feature, SpatialReferenceOrigin SpatialReferenceOrigin)
{
    public bool HasProducerSpatialReference => SpatialReferenceOrigin == SpatialReferenceOrigin.Producer;
}

internal readonly record struct AttributeRestoreContext(
    JsonElement? Properties,
    Dictionary<string, string>? TypeMap);

internal static class FeatureStreamFidelityCodec
{
    internal const string SridMemberKey = "__honua_srid";
    internal const string EwkbMemberKey = "__honua_geom_ewkb";
    internal const string AttrTypesMemberKey = "__honua_attr_types";

    public static string SerializeLine(GeoJsonArtifactWriter writer, IFeature feature)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(feature);

        var envelope = new FidelityEnvelope(
            feature.Geometry?.SRID ?? 0,
            FeatureStreamEwkbCodec.EncodeIfHasM(feature.Geometry),
            CollectLossyAttributeTypes(feature.Attributes));

        return envelope.IsEmpty
            ? writer.Write(feature)
            : writer.Write(BuildFidelityFeature(feature, envelope));
    }

    private readonly record struct FidelityEnvelope(
        int Srid,
        string? EwkbBase64,
        Dictionary<string, string>? AttrTypes)
    {
        public bool IsEmpty => Srid == 0 && EwkbBase64 is null && AttrTypes is null;
    }

    private static Feature BuildFidelityFeature(IFeature feature, FidelityEnvelope envelope)
    {
        var attributes = new AttributesTable();
        if (feature.Attributes is { } source)
        {
            foreach (var name in source.GetNames())
            {
                if (!IsReservedMember(name))
                {
                    attributes.Add(name, source.GetOptionalValue(name));
                }
            }
        }

        if (envelope.Srid > 0)
        {
            attributes.Add(SridMemberKey, envelope.Srid);
        }

        if (envelope.EwkbBase64 is not null)
        {
            attributes.Add(EwkbMemberKey, envelope.EwkbBase64);
        }

        if (envelope.AttrTypes is not null)
        {
            attributes.Add(AttrTypesMemberKey, envelope.AttrTypes);
        }

        return new Feature(feature.Geometry, attributes);
    }

    public static DecodedFeatureLine? DecodeLine(GeoJsonArtifactReader reader, string line)
    {
        ArgumentNullException.ThrowIfNull(reader);

        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var feature = reader.ReadFeatureElement(root);
        if (feature is null)
        {
            return null;
        }

        if (feature.Attributes is not { } attributes || !HasAnyReservedMember(attributes))
        {
            return new DecodedFeatureLine(feature, SpatialReferenceOrigin.None);
        }

        var restored = RestoreGeometry(feature.Geometry, attributes);
        var rebuilt = RebuildTypedAttributes(root, attributes);
        return new DecodedFeatureLine(new Feature(restored.Geometry, rebuilt), restored.Origin);
    }

    private static AttributesTable RebuildTypedAttributes(JsonElement root, IAttributesTable attributes)
    {
        var propertiesElement = root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object
            ? props
            : (JsonElement?)null;
        var context = new AttributeRestoreContext(propertiesElement, ReadTypeMap(propertiesElement));
        var rebuilt = new AttributesTable();
        foreach (var name in attributes.GetNames())
        {
            if (!IsReservedMember(name))
            {
                rebuilt.Add(name, RestoreTypedValue(name, attributes.GetOptionalValue(name), context));
            }
        }

        return rebuilt;
    }

    internal static Dictionary<string, string>? CollectLossyAttributeTypes(IAttributesTable? attributes)
    {
        if (attributes is null)
        {
            return null;
        }

        Dictionary<string, string>? map = null;
        foreach (var name in attributes.GetNames())
        {
            if (IsReservedMember(name))
            {
                continue;
            }

            if (LossyTypeCode(attributes.GetOptionalValue(name)) is { } code)
            {
                map ??= new Dictionary<string, string>(StringComparer.Ordinal);
                map[name] = code;
            }
        }

        return map;
    }

    internal static object? RestoreTypedValue(
        string name,
        object? fallback,
        AttributeRestoreContext context)
    {
        if (context.TypeMap is null || !context.TypeMap.TryGetValue(name, out var code)
            || context.Properties is not { } props
            || !props.TryGetProperty(name, out var raw)
            || raw.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return fallback;
        }

        return RestoreFromJsonElement(raw, code, fallback);
    }

    internal static string CanonicalSchemaType(object? value) => value switch
    {
        null or DBNull => "null",
        string => "string",
        bool => "bool",
        byte or sbyte or short or ushort or int or uint or long => "int64",
        ulong => "uint64",
        float => "float32",
        double => "float64",
        decimal => "decimal",
        DateTime => "datetime",
        DateTimeOffset => "datetimeoffset",
        DateOnly => "dateonly",
        TimeOnly => "timeonly",
        Guid => "guid",
        byte[] => "bytes",
        IAttributesTable or System.Collections.IDictionary => "object",
        System.Collections.IEnumerable => "array",
        _ => "string",
    };

    private static string? LossyTypeCode(object? value) => value switch
    {
        decimal => "dec",
        DateTime => "dt",
        DateTimeOffset => "dto",
        DateOnly => "date",
        TimeOnly => "time",
        Guid => "guid",
        byte[] => "bytes",
        ulong => "u64",
        float f when float.IsFinite(f) => "f32",
        _ => null,
    };

    private static object? RestoreFromJsonElement(JsonElement raw, string code, object? fallback) => code switch
    {
        "dec" when raw.ValueKind == JsonValueKind.Number && raw.TryGetDecimal(out var dec) => dec,
        "u64" when raw.ValueKind == JsonValueKind.Number && raw.TryGetUInt64(out var u64) => u64,
        "f32" when raw.ValueKind == JsonValueKind.Number && raw.TryGetSingle(out var f32) && float.IsFinite(f32) => f32,
        "dt" when raw.ValueKind == JsonValueKind.String
            && DateTime.TryParse(raw.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) => dt,
        "dto" when raw.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(raw.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto) => dto,
        "date" when raw.ValueKind == JsonValueKind.String
            && DateOnly.TryParseExact(raw.GetString(), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) => d,
        "time" when raw.ValueKind == JsonValueKind.String
            && TimeOnly.TryParseExact(raw.GetString(), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) => t,
        "guid" when raw.ValueKind == JsonValueKind.String && Guid.TryParse(raw.GetString(), out var g) => g,
        "bytes" when raw.ValueKind == JsonValueKind.String && raw.TryGetBytesFromBase64(out var bytes) => bytes,
        _ => fallback,
    };

    private readonly record struct RestoredGeometry(Geometry? Geometry, SpatialReferenceOrigin Origin);

    private static RestoredGeometry RestoreGeometry(Geometry? geoJsonGeometry, IAttributesTable attributes)
    {
        var parsedSrid = ReadExplicitSrid(attributes);
        var explicitSrid = parsedSrid ?? 0;

        if (attributes.Exists(EwkbMemberKey) && attributes.GetOptionalValue(EwkbMemberKey) is string ewkb && ewkb.Length > 0)
        {
            var restored = FeatureStreamEwkbCodec.DecodeBase64(ewkb, explicitSrid);
            return new RestoredGeometry(
                restored, restored.SRID > 0 ? SpatialReferenceOrigin.Producer : SpatialReferenceOrigin.None);
        }

        if (geoJsonGeometry is not null && explicitSrid > 0)
        {
            geoJsonGeometry.SRID = explicitSrid;
            return new RestoredGeometry(
                geoJsonGeometry, parsedSrid.HasValue ? SpatialReferenceOrigin.Producer : SpatialReferenceOrigin.None);
        }

        return new RestoredGeometry(geoJsonGeometry, SpatialReferenceOrigin.None);
    }

    private static int? ReadExplicitSrid(IAttributesTable attributes)
    {
        if (!attributes.Exists(SridMemberKey))
        {
            return null;
        }

        var rawSrid = attributes.GetOptionalValue(SridMemberKey);
        if (rawSrid is not (int or long)
            || !int.TryParse(
                Convert.ToString(rawSrid, CultureInfo.InvariantCulture),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var srid)
            || srid <= 0)
        {
            return null;
        }

        return srid;
    }

    private static Dictionary<string, string>? ReadTypeMap(JsonElement? propertiesElement)
    {
        if (propertiesElement is not { } props
            || !props.TryGetProperty(AttrTypesMemberKey, out var typeObj)
            || typeObj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in typeObj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } code)
            {
                map[prop.Name] = code;
            }
        }

        return map.Count > 0 ? map : null;
    }

    private static bool HasAnyReservedMember(IAttributesTable attributes)
        => attributes.Exists(SridMemberKey) || attributes.Exists(EwkbMemberKey) || attributes.Exists(AttrTypesMemberKey);

    internal static bool IsReservedMember(string name)
        => string.Equals(name, SridMemberKey, StringComparison.Ordinal)
            || string.Equals(name, EwkbMemberKey, StringComparison.Ordinal)
            || string.Equals(name, AttrTypesMemberKey, StringComparison.Ordinal);
}

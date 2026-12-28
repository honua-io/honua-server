// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

// Preserves M coordinates and lossy CLR attribute types on inline FeatureCollection artifacts
// without polluting individual GeoJSON feature.properties objects.
internal static class FeatureCollectionFidelity
{
    internal const string FeatureEwkbMemberName = "honua:featureEwkb";
    internal const string AttributeTypesMemberName = "honua:attributeTypes";

    public static void Write(Utf8JsonWriter writer, IReadOnlyList<IFeature> features)
    {
        WriteFeatureEwkb(writer, features);
        WriteAttributeTypes(writer, features);
    }

    public static void Apply(FeatureCollection features, JsonElement root)
    {
        ApplyFeatureEwkb(features, root);
        ApplyAttributeTypes(features, root);
    }

    private static void WriteFeatureEwkb(Utf8JsonWriter writer, IReadOnlyList<IFeature> features)
    {
        string?[]? encoded = null;
        for (var i = 0; i < features.Count; i++)
        {
            var ewkb = FeatureStreamEwkbCodec.EncodeIfHasM(features[i].Geometry);
            if (ewkb is null)
            {
                continue;
            }

            encoded ??= new string?[features.Count];
            encoded[i] = ewkb;
        }

        if (encoded is null)
        {
            return;
        }

        writer.WriteStartArray(FeatureEwkbMemberName);
        foreach (var item in encoded)
        {
            if (item is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteStringValue(item);
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteAttributeTypes(Utf8JsonWriter writer, IReadOnlyList<IFeature> features)
    {
        Dictionary<string, string>?[]? maps = null;
        for (var i = 0; i < features.Count; i++)
        {
            var map = FeatureStreamFidelityCodec.CollectLossyAttributeTypes(features[i].Attributes);
            if (map is null)
            {
                continue;
            }

            maps ??= new Dictionary<string, string>?[features.Count];
            maps[i] = map;
        }

        if (maps is null)
        {
            return;
        }

        writer.WriteStartArray(AttributeTypesMemberName);
        foreach (var map in maps)
        {
            if (map is null)
            {
                writer.WriteNullValue();
                continue;
            }

            writer.WriteStartObject();
            foreach (var (name, code) in map)
            {
                writer.WriteString(name, code);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void ApplyFeatureEwkb(FeatureCollection features, JsonElement root)
    {
        if (!root.TryGetProperty(FeatureEwkbMemberName, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        if (array.GetArrayLength() != features.Count)
        {
            throw new InvalidDataException("The per-feature EWKB array does not match the feature count.");
        }

        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } ewkb)
            {
                var fallbackSrid = features[index].Geometry?.SRID ?? 0;
                features[index].Geometry = FeatureStreamEwkbCodec.DecodeBase64(ewkb, fallbackSrid);
            }

            index++;
        }
    }

    private static void ApplyAttributeTypes(FeatureCollection features, JsonElement root)
    {
        if (!root.TryGetProperty(AttributeTypesMemberName, out var typeArray)
            || typeArray.ValueKind != JsonValueKind.Array
            || !root.TryGetProperty("features", out var featureArray)
            || featureArray.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        if (typeArray.GetArrayLength() != features.Count || featureArray.GetArrayLength() != features.Count)
        {
            throw new InvalidDataException("The per-feature attribute type array does not match the feature count.");
        }

        var index = 0;
        using var featureEnum = featureArray.EnumerateArray();
        foreach (var typeEntry in typeArray.EnumerateArray())
        {
            featureEnum.MoveNext();
            if (typeEntry.ValueKind == JsonValueKind.Object)
            {
                RestoreRowAttributes(features[index], featureEnum.Current, typeEntry);
            }

            index++;
        }
    }

    private static void RestoreRowAttributes(IFeature feature, JsonElement featureElement, JsonElement typeEntry)
    {
        if (feature.Attributes is null
            || !featureElement.TryGetProperty("properties", out var props)
            || props.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in typeEntry.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } code)
            {
                map[prop.Name] = code;
            }
        }

        if (map.Count == 0)
        {
            return;
        }

        var context = new AttributeRestoreContext(props, map);
        foreach (var (name, _) in map)
        {
            if (feature.Attributes.Exists(name))
            {
                feature.Attributes[name] = FeatureStreamFidelityCodec.RestoreTypedValue(
                    name, feature.Attributes.GetOptionalValue(name), context);
            }
        }
    }
}

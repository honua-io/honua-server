// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.Generation;

internal static class SceneExtrusionResolver
{
    public static double ResolveTopHeightMeters(SceneFeature feature, MetadataV2ExtrusionInfo extrusion)
        => UsableAttributeMeters(feature, extrusion.HeightField, extrusion.Unit)
            ?? DefaultHeightMeters(extrusion);

    public static double ResolveBaseHeightMeters(SceneFeature feature, MetadataV2ExtrusionInfo extrusion)
    {
        if (string.IsNullOrEmpty(extrusion.BaseHeightField))
        {
            return LowestVertexHeight(feature.Geometry) ?? 0.0;
        }

        return UsableAttributeMeters(feature, extrusion.BaseHeightField, extrusion.Unit) ?? 0.0;
    }

    public static bool HasUnusableHeight(SceneFeature feature, MetadataV2ExtrusionInfo extrusion)
        => IsUnusable(feature, extrusion.HeightField, extrusion.Unit)
            || (!string.IsNullOrEmpty(extrusion.BaseHeightField) && IsUnusable(feature, extrusion.BaseHeightField, extrusion.Unit));

    private static double? UsableAttributeMeters(SceneFeature feature, string fieldName, string? unit)
        => LookupNumericAttribute(feature, fieldName) is { } raw
            && ConvertVerticalToMeters(raw, unit) is var meters
            && MetadataV2ExtrusionValidator.IsUsableHeightMeters(meters)
                ? meters
                : null;

    private static bool IsUnusable(SceneFeature feature, string fieldName, string? unit)
        => LookupNumericAttribute(feature, fieldName) is { } raw
            && !MetadataV2ExtrusionValidator.IsUsableHeightMeters(ConvertVerticalToMeters(raw, unit));

    private static double DefaultHeightMeters(MetadataV2ExtrusionInfo extrusion)
    {
        var meters = ConvertVerticalToMeters(extrusion.DefaultHeight ?? 0.0, extrusion.Unit);
        return MetadataV2ExtrusionValidator.IsUsableHeightMeters(meters) ? meters : 0.0;
    }

    public static double? LookupNumericAttribute(SceneFeature feature, string fieldName)
    {
        if (!feature.Attributes.TryGetValue(fieldName, out var raw) || raw is null)
        {
            return null;
        }

        return raw switch
        {
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            short s => s,
            decimal m => (double)m,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) => v,
            _ => null
        };
    }

    public static double ConvertVerticalToMeters(double value, string? unit)
        => MetadataV2VerticalUnits.ToMeters(value, unit);

    private static double? LowestVertexHeight(SceneFeatureGeometry geometry)
    {
        double? lowest = null;
        foreach (var vertex in geometry.Vertices)
        {
            if (vertex.Height is { } height && (lowest is null || height < lowest))
            {
                lowest = height;
            }
        }

        return lowest;
    }
}

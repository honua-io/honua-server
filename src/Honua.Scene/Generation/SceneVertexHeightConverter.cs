// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.Generation;

internal static class SceneVertexHeightConverter
{
    public static SceneFeature ToMeters(SceneFeature feature, string verticalUnit)
    {
        if (!MetadataV2VerticalUnits.TryNormalize(verticalUnit, out var normalized)
            || normalized == MetadataV2VerticalUnits.Meters)
        {
            return feature;
        }

        var geometry = feature.Geometry;
        return feature with
        {
            Geometry = geometry with
            {
                Vertices = ConvertHeights(geometry.Vertices, normalized),
                Parts = geometry.Parts?
                    .Select(part => (IReadOnlyList<SceneVertex>)ConvertHeights(part, normalized))
                    .ToArray()
            }
        };
    }

    private static SceneVertex[] ConvertHeights(IReadOnlyList<SceneVertex> vertices, string verticalUnit)
    {
        var converted = new SceneVertex[vertices.Count];
        for (var i = 0; i < vertices.Count; i++)
        {
            var vertex = vertices[i];
            converted[i] = vertex.Height is { } height
                ? vertex with { Height = SceneExtrusionResolver.ConvertVerticalToMeters(height, verticalUnit) }
                : vertex;
        }

        return converted;
    }
}

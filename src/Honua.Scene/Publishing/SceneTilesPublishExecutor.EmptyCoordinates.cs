// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Infrastructure.Scene;

internal sealed partial class SceneTilesPublishExecutor
{
    // An empty point arrives as a vertex without finite coordinates. It has no place in a tile, and neither do
    // a line or polygon with such a vertex, while the other points of a multipoint keep theirs. A polygon that
    // only misses heights stands on its lowest vertex. Null when nothing is left.
    private static SceneFeature? WithoutEmptyCoordinates(SceneFeature feature)
    {
        var geometry = feature.Geometry;
        if (geometry.Vertices.All(IsFinite) && geometry.Vertices.Count > 0)
        {
            return feature;
        }

        if (geometry.Kind == SceneGeometryKind.Polygon && geometry.Vertices.Count > 0 && geometry.Vertices.All(HasFinitePosition))
        {
            return feature with { Geometry = WithLowestHeightWhereMissing(geometry) };
        }

        if (geometry.Kind != SceneGeometryKind.Point)
        {
            return null;
        }

        SceneVertex[] located = [.. geometry.Vertices.Where(IsFinite)];
        return located.Length == 0 ? null : feature with { Geometry = geometry with { Vertices = located } };
    }

    private static SceneFeatureGeometry WithLowestHeightWhereMissing(SceneFeatureGeometry geometry)
    {
        var lowest = geometry.Vertices.Where(IsFinite).Min(static vertex => vertex.Height);
        return geometry with
        {
            Vertices = Repair(geometry.Vertices),
            Parts = geometry.Parts?.Select(Repair).ToArray()
        };

        IReadOnlyList<SceneVertex> Repair(IReadOnlyList<SceneVertex> ring)
            => [.. ring.Select(vertex => IsFinite(vertex) ? vertex : vertex with { Height = lowest })];
    }

    private static bool IsFinite(SceneVertex vertex)
        => HasFinitePosition(vertex) && (vertex.Height is not { } height || double.IsFinite(height));

    private static bool HasFinitePosition(SceneVertex vertex)
        => double.IsFinite(vertex.Longitude) && double.IsFinite(vertex.Latitude);

    private sealed partial class CollectedFeatures
    {
        public int FeaturesWithEmptyCoordinates { get; private set; }

        // Null when the feature has no coordinates left.
        public SceneFeature? CountAndDropEmptyCoordinates(SceneFeature feature)
        {
            var located = WithoutEmptyCoordinates(feature);
            if (!ReferenceEquals(located, feature))
            {
                FeaturesWithEmptyCoordinates++;
            }

            return located;
        }

        public void WarnAboutEmptyCoordinates()
        {
            if (FeaturesWithEmptyCoordinates > 0)
            {
                Warnings.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} feature(s) have empty or non-finite coordinates; those coordinates were left out, a polygon without a height at a vertex uses its lowest one, and a feature with nothing left is not in the scene.",
                    FeaturesWithEmptyCoordinates));
            }
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Infrastructure.Scene;

internal sealed partial class SceneTilesPublishExecutor
{
    // An empty point arrives as a vertex without finite coordinates. It has no place in a tile, and neither do
    // a line or polygon with such a vertex, while the other points of a multipoint keep theirs. Null when
    // nothing is left.
    private static SceneFeature? WithoutEmptyCoordinates(SceneFeature feature)
    {
        var geometry = feature.Geometry;
        if (geometry.Vertices.All(IsFinite) && geometry.Vertices.Count > 0)
        {
            return feature;
        }

        if (geometry.Kind != SceneGeometryKind.Point)
        {
            return null;
        }

        SceneVertex[] located = [.. geometry.Vertices.Where(IsFinite)];
        return located.Length == 0 ? null : feature with { Geometry = geometry with { Vertices = located } };
    }

    private static bool IsFinite(SceneVertex vertex)
        => double.IsFinite(vertex.Longitude)
            && double.IsFinite(vertex.Latitude)
            && (vertex.Height is not { } height || double.IsFinite(height));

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
                    "{0} feature(s) have empty or non-finite coordinates; those coordinates were left out, and so was a feature with no other coordinates.",
                    FeaturesWithEmptyCoordinates));
            }
        }
    }
}

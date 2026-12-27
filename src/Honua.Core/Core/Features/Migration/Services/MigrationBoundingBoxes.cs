// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Migration.Services;

internal static class MigrationBoundingBoxes
{
    internal static double[]? Normalize(double[]? bbox, int? srid = null)
    {
        if (bbox is null || bbox.Length != 4)
        {
            return null;
        }

        var minY = Math.Min(bbox[1], bbox[3]);
        var maxY = Math.Max(bbox[1], bbox[3]);
        if (IsGeographic(srid) && BoundingBox.Create(bbox[0], minY, bbox[2], maxY, srid).IsAntimeridianCrossing)
        {
            return [bbox[0], minY, bbox[2], maxY];
        }

        var minX = Math.Min(bbox[0], bbox[2]);
        var maxX = Math.Max(bbox[0], bbox[2]);
        return [minX, minY, maxX, maxY];
    }

    internal static bool Overlap(double[] a, double[] b, int? srid = null)
        => IsGeographic(srid)
            ? BoundingBox.FromArray(a, srid).Intersects(BoundingBox.FromArray(b, srid))
            : a[0] <= b[2] && a[2] >= b[0] && a[1] <= b[3] && a[3] >= b[1];

    internal static string Format(double[] bbox)
        => string.Create(CultureInfo.InvariantCulture,
            $"[{bbox[0]},{bbox[1]},{bbox[2]},{bbox[3]}]");

    private static bool IsGeographic(int? srid)
        => srid is > 0 && GeographicSridClassifier.IsGeographicSrid(srid);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;

namespace Honua.Protocols.Ogc.Api.Coverages.Services;

// The box follows the axis order of the CRS that Content-Crs names beside it.
internal static class CoverageContentBbox
{
    internal static string Format(RasterExtent extent, AxisOrder axisOrder)
    {
        double[] bounds = axisOrder == AxisOrder.NorthEast
            ? [extent.YMin, extent.XMin, extent.YMax, extent.XMax]
            : [extent.XMin, extent.YMin, extent.XMax, extent.YMax];
        return string.Join(',', bounds.Select(static bound => bound.ToString("G17", CultureInfo.InvariantCulture)));
    }

    internal static AxisOrder AxisOrderOf(string? contentCrs)
        => SpatialReferenceHelpers.TryParseCrsDefinition(contentCrs, out var crs) ? crs.AxisOrder : AxisOrder.EastNorth;
}

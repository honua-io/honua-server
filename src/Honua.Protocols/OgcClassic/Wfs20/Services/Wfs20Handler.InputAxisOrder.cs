// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml.Linq;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

// The GML and BBOX parsers read ordinates in the EPSG axis order. A spatial_ref_sys entry can
// declare another one. Output follows the registry, so input in the registry's order is
// restated before it reaches the parsers.
internal sealed partial class Wfs20Handler
{
    private async ValueTask<CrsDefinition> WithOfficialAxisOrderAsync(
        CrsDefinition crs,
        CancellationToken cancellationToken)
    {
        if (string.Equals(crs.Uri, SpatialReferenceHelpers.Crs84Uri, StringComparison.Ordinal))
        {
            return crs;
        }

        var registered = await _crsRegistry.ResolveBySridAsync(crs.Srid, cancellationToken).ConfigureAwait(false);
        return registered is { } official
            ? crs with { AxisOrder = official.AxisOrder, IsGeographic = official.IsGeographic }
            : crs;
    }

    // Swapping is its own inverse, so this converts official-order ordinates to the parser's
    // order and parser-order ordinates back to the official order.
    private async ValueTask<XElement> ToggleOfficialAxisOrderAsync(
        XElement filter,
        int defaultSrid,
        CancellationToken cancellationToken)
    {
        var toggled = new XElement(filter);
        var changed = false;
        foreach (var geometry in GmlOrdinateAxes.TopLevelGeometries(toggled).ToArray())
        {
            if (ResolveEpsgGeometryCrs(geometry, defaultSrid) is not { } epsg)
            {
                continue;
            }

            var official = await WithOfficialAxisOrderAsync(epsg, cancellationToken).ConfigureAwait(false);
            if (official.AxisOrder != epsg.AxisOrder)
            {
                GmlOrdinateAxes.SwapHorizontalAxes(geometry);
                changed = true;
            }
        }

        return changed ? toggled : filter;
    }

    // Legacy XY ordinates are first put in the parser's order; restating them in the official
    // order lets the shared filter path align them like any other client filter.
    private async ValueTask<XElement> RestateLegacyFilterInOfficialAxisOrderAsync(
        XElement filter,
        int defaultSrid,
        CancellationToken cancellationToken)
    {
        if (filter.Annotation<LegacyWfs10Coordinates>() is null)
        {
            return filter;
        }

        return await ToggleOfficialAxisOrderAsync(
            PrepareLegacyTransactionFilter(filter, defaultSrid),
            defaultSrid,
            cancellationToken).ConfigureAwait(false);
    }

    // WFS 1.0.0 writes the longitude or the easting first in every CRS, also when srsName is a URN or omitted.
    private static XElement RestateWfs10Filter(XElement filter, int defaultSrid)
    {
        var restated = new XElement(filter);
        foreach (var geometry in GmlOrdinateAxes.TopLevelGeometries(restated).ToArray())
        {
            if (ResolveEpsgGeometryCrs(geometry, defaultSrid) is { AxisOrder: AxisOrder.NorthEast })
            {
                GmlOrdinateAxes.SwapHorizontalAxes(geometry);
            }
        }

        return restated;
    }

    private static CrsDefinition? ResolveEpsgGeometryCrs(XElement geometry, int defaultSrid)
    {
        var srsName = geometry.Attribute("srsName")?.Value;
        return SpatialReferenceHelpers.TryParseCrsDefinition(
            string.IsNullOrWhiteSpace(srsName) ? defaultSrid.ToString(CultureInfo.InvariantCulture) : srsName,
            out var crs)
            ? crs
            : null;
    }
}

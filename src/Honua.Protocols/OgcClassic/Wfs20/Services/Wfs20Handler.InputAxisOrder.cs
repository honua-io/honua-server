// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml.Linq;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

// The GML and BBOX parsers read ordinates in each CRS's conventional order: geographic
// north-first, projected east-first. Some projected CRSs (EPSG:3035, 2193, 2180, 31466) are
// officially northing-first. Output follows the registry's official order, so input in that
// official order is resolved through the same registry before it reaches the parsers.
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
            if (ResolveConventionalGeometryCrs(geometry, defaultSrid) is not { } conventional)
            {
                continue;
            }

            var official = await WithOfficialAxisOrderAsync(conventional, cancellationToken).ConfigureAwait(false);
            if (official.AxisOrder != conventional.AxisOrder)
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

    private static CrsDefinition? ResolveConventionalGeometryCrs(XElement geometry, int defaultSrid)
    {
        var srsName = geometry.Attribute("srsName")?.Value;
        return SpatialReferenceHelpers.TryParseCrsDefinition(
            string.IsNullOrWhiteSpace(srsName) ? defaultSrid.ToString(CultureInfo.InvariantCulture) : srsName,
            out var crs)
            ? crs with { AxisOrder = ResolveConventionalAxisOrder(crs) }
            : null;
    }

    private static AxisOrder ResolveConventionalAxisOrder(CrsDefinition crs)
        => string.Equals(crs.Uri, SpatialReferenceHelpers.Crs84Uri, StringComparison.Ordinal)
            ? AxisOrder.EastNorth
            : crs.IsGeographic
                ? AxisOrder.NorthEast
                : AxisOrder.EastNorth;
}

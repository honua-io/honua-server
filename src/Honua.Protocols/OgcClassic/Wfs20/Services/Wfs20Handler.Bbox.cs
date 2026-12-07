// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private const double MaxLatitude = 90.0;
    private const double MaxLongitude = 180.0;

    private readonly record struct BboxQuery(string? Bbox, MetadataV2Object Resource, string? WfsVersion);

    private async ValueTask<SpatialFilter?> ParseBboxFilterForResourceAsync(
        BboxQuery query,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query.Bbox))
        {
            return null;
        }

        var parts = SplitBbox(query.Bbox);
        var crs = await WithOfficialAxisOrderAsync(
            ResolveBboxCrs(parts, query.Resource.ReadSrid() ?? SpatialReference.WGS84.Wkid),
            cancellationToken).ConfigureAwait(false);
        return CreateBboxFilter(parts, crs, query.WfsVersion);
    }

    internal static string[] SplitBbox(string bbox)
    {
        var parts = bbox.Split(',', StringSplitOptions.TrimEntries);
        return parts.Length is 4 or 5 && !parts.Any(string.IsNullOrEmpty)
            ? parts
            : throw InvalidBbox("BBOX must contain 4 coordinates and an optional CRS identifier.");
    }

    // A zoomed-out client view reaches past the world; WMS draws such a box, so WFS clamps it to
    // the valid geographic range instead of refusing it. Non-finite ordinates stay unclamped so
    // validation still rejects them.
    internal static string ClampToGeographicRange(string bboxCoordinates, AxisOrder axisOrder)
    {
        var parsed = BoundingBoxOrdinates.Parse(bboxCoordinates);
        if (parsed.Ordinates.Length != 4)
        {
            return bboxCoordinates;
        }

        var latitudeFirst = axisOrder == AxisOrder.NorthEast;
        var clamped = parsed.Ordinates
            .Select((ordinate, index) => !double.IsFinite(ordinate)
                ? ordinate
                : (index % 2 == 0) == latitudeFirst
                    ? ClampLatitude(ordinate)
                    : ClampLongitude(ordinate))
            .Select(ordinate => ordinate.ToString("R", CultureInfo.InvariantCulture));
        return string.Join(',', clamped);
    }

    private static double ClampLatitude(double latitude) => Math.Clamp(latitude, -MaxLatitude, MaxLatitude);

    private static double ClampLongitude(double longitude) => Math.Clamp(longitude, -MaxLongitude, MaxLongitude);
}

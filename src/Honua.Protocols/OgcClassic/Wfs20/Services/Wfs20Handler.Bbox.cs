// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using BoundingBoxOrdinates = Honua.Core.Features.Validation.BoundingBoxOrdinates;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private const double MaxLatitude = 90.0;
    private const double MaxLongitude = 180.0;

    private readonly record struct BboxQuery(string? Bbox, MetadataV2Object Resource, string? WfsVersion);

    private async Task<SpatialFilter?> ParseBboxFilterForResourceAsync(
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

    private static BoundingBox ParseBboxBounds(string[] parts, CrsDefinition crs)
    {
        const string error = "BBOX contains invalid numeric coordinates or is outside supported CRS bounds.";
        var coordinates = parts.Length == 4 ? parts : parts[..4];
        // Only projected input is length-limited. Geographic input has always been normalized first.
        if (!crs.IsGeographic && ExceedsBboxLength(coordinates))
        {
            throw InvalidBbox(error);
        }

        var parsed = BoundingBoxOrdinates.Parse(coordinates);
        var box = RasterParsingHelpers.ReadBoundingBox(parsed, crs.AxisOrder) ?? throw InvalidBbox(error);
        if (!crs.IsGeographic)
        {
            return RasterParsingHelpers.IsValidProjectedBox(box) ? box : throw InvalidBbox(error);
        }

        // Zoomed-out views can extend beyond the world. Clamp only after rejecting non-finite input.
        var clamped = BoundingBox.Create(
            Math.Clamp(box.MinX, -MaxLongitude, MaxLongitude),
            Math.Clamp(box.MinY, -MaxLatitude, MaxLatitude),
            Math.Clamp(box.MaxX, -MaxLongitude, MaxLongitude),
            Math.Clamp(box.MaxY, -MaxLatitude, MaxLatitude));
        return RasterParsingHelpers.IsValidGeographicBox(clamped) ? clamped : throw InvalidBbox(error);
    }

    private static bool ExceedsBboxLength(string[] coordinates)
    {
        const int commaCount = 3;
        var length = (long)coordinates[0].Length + coordinates[1].Length + coordinates[2].Length + coordinates[3].Length;
        return length + commaCount > RasterParsingHelpers.MaxBboxLength;
    }
}

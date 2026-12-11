// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Tests.Features.ProtocolParity;

public sealed record ParityCase(string Surface, string Layer, ParityQuery Query)
{
    public bool ReturnsFeatures => !Query.ExpectsError() && Query.ExpectedIds(ParityLayers.Get(Layer)).Count > 0;

    public bool OnElevatedLayer => ParityLayers.Get(Layer).HasZ;
}

// A known cross-protocol mismatch: the cases an open honua-server issue covers. Its cases run as skipped
// theory rows naming the issue; delete the entry in the change that fixes the issue to turn them on.
public sealed record KnownParityMismatch(int Issue, Func<ParityCase, bool> Covers);

public static class ParityKnownMismatches
{
    public const int ProjectedWorldBboxMatchesNothing = 10942;
    public const int WfsGeoJsonOmitsProjectedCrs = 10946;
    public const int StacMalformedLimitHasEmptyBody = 10972;
    public const int HttpReadersDropZ = 10945;
    public const int McpDropsZ = 10990;
    public const int StacOmitsNullProperties = 10991;

    private static readonly string[] SurfacesFilteringByBbox =
        ["ogc-features-json", "ogc-features-csv", "wfs-geojson", "wfs-csv", "odata", "stac", "gsr-query-json", "gsr-query-geojson", "grpc", "mcp"];

    private static readonly string[] SurfacesDroppingZ =
        ["ogc-features-json", "ogc-features-csv", "wfs-geojson", "wfs-csv", "odata", "stac"];

    public static readonly IReadOnlyList<KnownParityMismatch> All =
    [
        new(ProjectedWorldBboxMatchesNothing, static parityCase =>
            SurfacesFilteringByBbox.Contains(parityCase.Surface) && parityCase.Layer == ParityLayers.UtmPoints.Key
            && parityCase.Query == ParityQuery.WorldBbox),
        new(WfsGeoJsonOmitsProjectedCrs, static parityCase =>
            parityCase.Surface == "wfs-geojson" && ParityLayers.Get(parityCase.Layer).StorageSrid != ParityNormalizer.Wgs84
            && parityCase.ReturnsFeatures),
        new(StacMalformedLimitHasEmptyBody, static parityCase =>
            parityCase.Surface == "stac" && parityCase.Query == ParityQuery.InvalidLimit),
        new(HttpReadersDropZ, static parityCase =>
            SurfacesDroppingZ.Contains(parityCase.Surface) && parityCase.OnElevatedLayer && parityCase.ReturnsFeatures),
        new(McpDropsZ, static parityCase =>
            parityCase.Surface == "mcp" && parityCase.OnElevatedLayer && parityCase.ReturnsFeatures),
        // Feature 2 of the attribute layer is the row whose optional fields are all null.
        new(StacOmitsNullProperties, static parityCase =>
            parityCase.Surface == "stac" && parityCase.Layer == ParityLayers.AttributeVariety.Key
            && parityCase.ReturnsFeatures && parityCase.Query.ExpectedIds(ParityLayers.AttributeVariety).Contains(ParityLayer.SingleFeatureId)),
    ];

    public static int? IssueFor(ParityCase parityCase)
        => All.FirstOrDefault(mismatch => mismatch.Covers(parityCase))?.Issue;
}

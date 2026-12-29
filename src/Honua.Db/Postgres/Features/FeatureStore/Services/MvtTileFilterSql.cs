// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal readonly record struct MvtTileFilterContext
{
    public required int LayerSrid { get; init; }
    public required int TargetTileSrid { get; init; }
    public required bool IsGeographicTile { get; init; }
    public required int Zoom { get; init; }
    public required bool IsCustomGrid { get; init; }
}

internal readonly record struct MvtTileEnvelopeTransform
{
    public required string BufferedEnvelope { get; init; }
    public required double TileWidth { get; init; }
    public required int LayerSrid { get; init; }
    public required int TargetTileSrid { get; init; }
    public DatumTransformationSelection? Selection { get; init; }
}

// Transforming a world-scale tile envelope (z0..z4 in Web Mercator, z0..z3 in CRS:84) into a local
// projected CRS (such as State Plane or UTM) collapses or folds across the projection's singular
// meridians and drops valid features. At those coarse zooms, filter the already-transformed tile
// geometry in tile CRS; at finer zooms, densify the tile envelope before transforming into the
// layer CRS so curved edges still capture features while keeping the storage GiST index scan.
internal static class MvtTileFilterSql
{
    private const int ProjectedTileFilterMaxWebMercatorZoom = 4;
    private const int ProjectedTileFilterMaxGeographicZoom = 3;
    private const double CoarseProjectedTileWidthMeters = 2_500_000.0;
    private const double CoarseGeographicTileWidthDegrees = 22.5;
    private const int EnvelopeEdgeSegments = 16;

    internal static (string FilterGeometry, string FilterEnvelope) ResolveTileFilter(
        MvtTileFilterContext context,
        MvtTileEnvelopeTransform transform,
        (string StorageGeometry, string TileGeometry) geometries)
        => ShouldFilterInTileCrs(context, transform.TileWidth)
            ? (geometries.TileGeometry, transform.BufferedEnvelope)
            : (geometries.StorageGeometry, BuildTransformedFilterEnvelope(transform));

    internal static bool WrapsAntimeridian(int layerSrid, int targetTileSrid)
        => GeographicSridClassifier.IsGeographicSrid(layerSrid)
            && SpatialReferenceExtensions.IsWebMercatorSrid(targetTileSrid);

    internal static string BuildTileIntersectsClause(string geometry, string filterEnvelopeSql)
        => $"{geometry} && {filterEnvelopeSql} AND ST_Intersects({geometry}, {filterEnvelopeSql})";

    // DatumTransformSql.ClipToWebMercatorBand moves parts past +/-180 degrees by +/-360 degrees
    // into the Web Mercator band. Probing the envelope and its +/-360 degree shifts as separate
    // &&/ST_Intersects branches keeps the storage GiST index via BitmapOr while selecting
    // shapes whose moved part falls inside a far-edge tile.
    internal static string BuildWrappedTileIntersectsClause(string geometry, string filterEnvelopeSql)
    {
        var east = $"(SELECT ST_Translate({filterEnvelopeSql}, 360, 0))";
        var west = $"(SELECT ST_Translate({filterEnvelopeSql}, -360, 0))";
        return $"(({BuildTileIntersectsClause(geometry, filterEnvelopeSql)}) "
            + $"OR ({BuildTileIntersectsClause(geometry, east)}) "
            + $"OR ({BuildTileIntersectsClause(geometry, west)}))";
    }

    internal static bool ShouldFilterInTileCrs(MvtTileFilterContext context, double tileWidth = 0)
    {
        if (context.LayerSrid == context.TargetTileSrid
            || GeographicSridClassifier.IsGeographicSrid(context.LayerSrid)
            || SpatialReferenceExtensions.IsWebMercatorSrid(context.LayerSrid))
        {
            return false;
        }

        if (!context.IsCustomGrid)
        {
            return context.Zoom <= (context.IsGeographicTile
                ? ProjectedTileFilterMaxGeographicZoom
                : ProjectedTileFilterMaxWebMercatorZoom);
        }

        return tileWidth > 0
            && double.IsFinite(tileWidth)
            && tileWidth >= (context.IsGeographicTile
                ? CoarseGeographicTileWidthDegrees
                : CoarseProjectedTileWidthMeters);
    }

    internal static string BuildTransformedFilterEnvelope(MvtTileEnvelopeTransform input)
    {
        var envelope = ShouldDensify(input)
            ? DensifyEnvelope(input.BufferedEnvelope, input.TileWidth)
            : input.BufferedEnvelope;
        return input.Selection is null
            ? $"ST_Transform({envelope}, {input.LayerSrid})"
            : DatumTransformSql.BuildTransformExpression(
                envelope,
                input.LayerSrid,
                DatumOutputSelection.Inverse(input.Selection),
                input.TargetTileSrid);
    }

    private static bool ShouldDensify(MvtTileEnvelopeTransform input)
        => input.TileWidth > 0
            && double.IsFinite(input.TileWidth)
            && !GeographicSridClassifier.IsGeographicSrid(input.LayerSrid)
            && !SpatialReferenceExtensions.IsWebMercatorSrid(input.LayerSrid);

    private static string DensifyEnvelope(string bufferedEnvelope, double tileWidth)
    {
        var maxSegmentLength = (tileWidth / EnvelopeEdgeSegments).ToString("R", CultureInfo.InvariantCulture);
        return $"ST_Segmentize({bufferedEnvelope}, {maxSegmentLength})";
    }
}

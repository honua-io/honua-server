// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure.Transforms;

namespace Honua.Db.Postgres.Features.Raster;

internal static class RasterMapBboxSql
{
    private const string BboxSrid = "@bboxSrid";
    private const int MinSegmentsPerSide = 64;

    internal static string In(string sridSql)
        => $"ST_MakeEnvelope(@bboxMinX, @bboxMinY, @bboxMaxX, @bboxMaxY, {sridSql})";

    // The bbox passes through geographic coordinates, where it is cut to the part of the world the target CRS
    // can represent, and its edges are densified because they curve in the target. A target that records no
    // area of use gives nothing to cut to, and a densified edge could leave its domain and fail the statement,
    // so it transforms the corners alone. OFFSET 0 keeps the planner from evaluating that corner transform for
    // constant inputs when another branch applies.
    internal static string TransformedTo(string targetSridSql, int bboxSrid)
    {
        var geographicSrid = GeographicSridClassifier.IsGeographicSrid(bboxSrid) ? bboxSrid : SpatialReference.WGS84.Wkid;
        var step = "LEAST("
            + $"GREATEST(ST_XMax(c.part) - ST_XMin(c.part), ST_YMax(c.part) - ST_YMin(c.part), 1e-9) / {MinSegmentsPerSide}, "
            + $"{DatumTransformSql.FilterDensifyDegrees.ToString(CultureInfo.InvariantCulture)})";
        return $"""
            (SELECT CASE WHEN l.box IS NULL THEN ST_Envelope(ST_Transform(t.bbox, t.srid))
                         ELSE (SELECT CASE WHEN ST_IsEmpty(c.part) THEN ST_SetSRID('POLYGON EMPTY'::geometry, t.srid)
                                           ELSE ST_Envelope(ST_Transform(ST_Segmentize(c.part, {step}), t.srid)) END
                               FROM ({CutToBox(bboxSrid, geographicSrid)}) c)
                    END
             FROM (SELECT {In(BboxSrid)} AS bbox, {targetSridSql} AS srid OFFSET 0) t
             LEFT JOIN LATERAL ({RepresentableBox()}) l ON true)
            """;
    }

    private static string CutToBox(int bboxSrid, int geographicSrid)
        => $"""
            SELECT ST_CollectionExtract(ST_Collect(ST_Intersection(
                       g.bbox, ST_Translate(ST_SetSRID(l.box, {geographicSrid}), turn, 0))), 3) AS part
            FROM (SELECT {ToGeographic("t.bbox", bboxSrid, geographicSrid)} AS bbox) g
            CROSS JOIN unnest(ARRAY[-360, 0, 360]) AS turn
            """;

    private static string ToGeographic(string bbox, int bboxSrid, int geographicSrid)
        => bboxSrid == geographicSrid
            ? bbox
            : SpatialReferenceExtensions.IsWebMercatorSrid(bboxSrid)
                ? $"ST_Transform({bbox}, {geographicSrid})"
                : DatumTransformSql.BuildProjectedEnvelopeToGeographicSql(
                    bbox, new DatumTransformSql.FilterTransform(bboxSrid, geographicSrid, Selection: null), geographicSrid);

    private static string RepresentableBox()
    {
        var geographic = $"t.srid IN ({DatumTransformSql.GeographicSridListLiteral})";
        var mercator = $"t.srid = {RasterWebMercatorSql.TileSrid.ToString(CultureInfo.InvariantCulture)}";
        var projectedSrid = $"CASE WHEN t.srid <> {BboxSrid} AND NOT ({geographic}) AND NOT ({mercator}) THEN t.srid END";
        var areaOfUse = AreaOfUseSql.UnwrappedBox(projectedSrid, PostGisCoordinateTransformService.AreaOfUseMarginDegrees);
        return $"""
            SELECT ST_MakeEnvelope(-180, -90, 180, 90) AS box WHERE t.srid <> {BboxSrid} AND {geographic}
            UNION ALL
            SELECT ST_SetSRID({DatumTransformSql.BuildWebMercatorClipEnvelope(SpatialReference.WGS84.Wkid)}, 0)
            WHERE t.srid <> {BboxSrid} AND {mercator}
            UNION ALL
            {areaOfUse}
            """;
    }
}

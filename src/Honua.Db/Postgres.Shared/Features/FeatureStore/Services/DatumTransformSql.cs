// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal static class DatumTransformSql
{
    public static string BuildTransformExpression(
        string operand,
        int toSrid,
        DatumTransformationSelection? selection,
        int? fromSrid = null)
    {
        if (selection is { RequiresCoordinateEpoch: true, CoordinateEpoch: null })
        {
            throw new ArgumentException("This datum transformation requires coordinateEpoch in decimal years.", nameof(selection));
        }

        if (selection?.ProjPipeline is { Length: > 0 } pipeline)
        {
            // The catalog pair is geographic. Projected endpoints keep that pipeline
            // and let PROJ's defining conversion move between the projected CRS and
            // the geographic CRS the grid expects.
            var needsInner = fromSrid is int sourceSrid && sourceSrid != selection.FromSrid;
            var needsOuter = toSrid != selection.ToSrid;
            if (needsInner || needsOuter)
            {
                return BuildComposedTransformExpression(
                    operand, toSrid, selection, pipeline, fromSrid, needsInner);
            }

            // ST_Transform's text argument is a source CRS, not an operation.
            // A catalog null transformation preserves every ordinate in either
            // direction; only the destination SRID changes. Do not clip: a noop
            // must keep the ordinates even when the destination SRID is Web Mercator.
            if (pipeline.Trim().Equals("+proj=noop", StringComparison.Ordinal))
            {
                return $"ST_SetSRID({operand}, {toSrid})";
            }

            // A PROJ pipeline is direction-sensitive (a +proj=hgridshift NADCON/NTv2 step
            // shifts the opposite way from its inverse). The catalog stores the forward
            // pipeline verbatim for reverse selections and only flips TransformForward, so the
            // reverse direction must invert the pipeline here — otherwise a reverse selection
            // (e.g. NAD83 -> NAD27) would apply the forward shift and move coordinates roughly
            // twice the intended correction in the wrong direction. Mirrors the
            // import-path guard, but applies the inverse rather than dropping the pipeline.
            var orientedPipeline = ProjPipelineInverter.Orient(pipeline, selection.TransformForward);
            var pipelineOperand = ClampGeographicOperandForWebMercator(operand, fromSrid, toSrid);
            return $"ST_TransformPipeline({pipelineOperand}, {QuoteLiteral(orientedPipeline)}, {toSrid})";
        }

        var transformedOperand = ClampGeographicOperandForWebMercator(operand, fromSrid, toSrid);
        return $"ST_Transform({transformedOperand}, {toSrid})";
    }

    // A projected CRS is defined only near its area of use: PROJ aborts the statement for a point
    // outside its domain (a state plane zone at the South Pole) and folds far-away points into nonsense
    // (a UTM zone on the other side of the globe), and a box transformed by its corners alone bends into
    // the wrong shape. A query geometry headed into a projected storage CRS is therefore first clipped,
    // in geographic coordinates, to the CRS area of use widened by a margin, and densified so its edges
    // follow the projection. A storage CRS without a recorded area of use keeps the plain transform.
    internal const double AreaOfUseMarginDegrees = 10;
    internal const double FilterDensifyDegrees = 0.5;
    internal const double PolarLatitudeLimit = 89.5;
    internal const int ProjectedEnvelopeEdgeSegments = 256;

    internal sealed record FilterTransform(int FromSrid, int ToSrid, DatumTransformationSelection? Selection)
    {
        public SpatialRelationship? Relationship { get; init; }
        public bool IsEnvelope { get; init; }
    }

    public static string BuildFilterTransformExpression(string operand, FilterTransform transform)
    {
        if (NeedsProjectedEnvelopeTransform(transform))
        {
            return BuildProjectedEnvelopeTransformExpression(operand, transform);
        }

        var bounded = NeedsAreaOfUseClip(transform)
            ? ClipToAreaOfUse(operand, transform.FromSrid, transform.ToSrid)
            : operand;
        return BuildTransformExpression(bounded, transform.ToSrid, transform.Selection, transform.FromSrid);
    }

    // A projected box transformed by its 4 corners drops curved edges in geographic/Mercator storage
    // and collapses to a degenerate strip when the box encloses a pole or crosses the antimeridian.
    private static bool NeedsProjectedEnvelopeTransform(FilterTransform transform)
        => transform.IsEnvelope
           && transform.FromSrid != transform.ToSrid
           && transform.FromSrid > 0
           && transform.ToSrid > 0
           && !GeographicSridClassifier.IsGeographicSrid(transform.FromSrid)
           && !SpatialReferenceExtensions.IsWebMercatorSrid(transform.FromSrid)
           && (GeographicSridClassifier.IsGeographicSrid(transform.ToSrid)
               || SpatialReferenceExtensions.IsWebMercatorSrid(transform.ToSrid))
           && transform.Relationship is not (SpatialRelationship.WithinDistance
               or SpatialRelationship.BeyondDistance
               or SpatialRelationship.NearestNeighbor);

    private static string BuildProjectedEnvelopeTransformExpression(string operand, FilterTransform transform)
    {
        if (GeographicSridClassifier.IsGeographicSrid(transform.ToSrid))
        {
            return BuildProjectedEnvelopeToGeographicSql(operand, transform, transform.ToSrid);
        }

        // Projected -> Web Mercator: when no custom datum pipeline is requested, route through WGS84
        // with curved-edge densification and polar/antimeridian handling, then clamp to Web Mercator.
        if (transform.Selection is null)
        {
            var wgs84 = SpatialReference.WGS84.Wkid;
            var geographicEnvelope = BuildProjectedEnvelopeToGeographicSql(
                operand,
                transform with { Selection = null },
                wgs84);
            return BuildTransformExpression(geographicEnvelope, transform.ToSrid, selection: null, fromSrid: wgs84);
        }

        var densified =
            $"(SELECT CASE WHEN ST_IsEmpty(g.proj) OR GREATEST(ST_XMax(g.proj) - ST_XMin(g.proj), ST_YMax(g.proj) - ST_YMin(g.proj)) <= 0 "
            + $"THEN g.proj ELSE ST_Segmentize(g.proj, GREATEST(ST_XMax(g.proj) - ST_XMin(g.proj), ST_YMax(g.proj) - ST_YMin(g.proj), 1e-9) / {ProjectedEnvelopeEdgeSegments}) END "
            + $"FROM (SELECT {operand} AS proj) g)";
        return BuildTransformExpression(densified, transform.ToSrid, transform.Selection, transform.FromSrid);
    }

    private static string BuildProjectedEnvelopeToGeographicSql(
        string operand,
        FilterTransform transform,
        int geoSrid)
    {
        var geoSridText = geoSrid.ToString(CultureInfo.InvariantCulture);
        var fromSridText = transform.FromSrid.ToString(CultureInfo.InvariantCulture);
        var segments = ProjectedEnvelopeEdgeSegments.ToString(CultureInfo.InvariantCulture);
        var densifiedProj = $"ST_Segmentize(g.proj, GREATEST(ST_XMax(g.proj) - ST_XMin(g.proj), ST_YMax(g.proj) - ST_YMin(g.proj), 1e-9) / {segments})";
        var directTransform = BuildTransformExpression("g.proj", geoSrid, transform.Selection, transform.FromSrid);
        var denseTransform = BuildTransformExpression(densifiedProj, geoSrid, transform.Selection, transform.FromSrid);

        return "(SELECT CASE "
            + $"WHEN ST_IsEmpty(g.proj) OR GREATEST(ST_XMax(g.proj) - ST_XMin(g.proj), ST_YMax(g.proj) - ST_YMin(g.proj)) <= 0 THEN {directTransform} "
            + $"WHEN ST_GeometryType(g.proj) <> 'ST_Polygon' OR ST_NumInteriorRings(g.proj) <> 0 THEN {denseTransform} "
            + $"ELSE ({BuildUnwrappedRingCteSql(denseTransform, fromSridText, geoSridText)}{BuildPolarRebuildAndClipSql(geoSridText)}) "
            + $"END FROM (SELECT {operand} AS proj) g)";
    }

    private static string BuildUnwrappedRingCteSql(string denseTransform, string fromSridText, string geoSridText)
        => $"WITH dense AS (SELECT {denseTransform} AS geom), "
            + "pts AS (SELECT (dp).path[1] AS idx, ST_X((dp).geom) AS x, ST_Y((dp).geom) AS y FROM dense, LATERAL ST_DumpPoints(ST_ExteriorRing(dense.geom)) AS dp), "
            + "steps AS (SELECT idx, x, y, "
            + "CASE WHEN idx = 1 THEN 0.0 ELSE abs(x - lag(x) OVER (ORDER BY idx)) END AS raw_abs_dx, "
            + "CASE WHEN idx = 1 THEN 0.0 "
            + "WHEN x - lag(x) OVER (ORDER BY idx) > 180.0 THEN (x - lag(x) OVER (ORDER BY idx)) - 360.0 "
            + "WHEN x - lag(x) OVER (ORDER BY idx) < -180.0 THEN (x - lag(x) OVER (ORDER BY idx)) + 360.0 "
            + "ELSE x - lag(x) OVER (ORDER BY idx) END AS step_dx FROM pts), "
            + "unwrapped AS (SELECT idx, y, raw_abs_dx, first_value(x) OVER (ORDER BY idx) + sum(step_dx) OVER (ORDER BY idx) AS ux FROM steps), "
            + "stats AS (SELECT "
            + "bool_or(raw_abs_dx > 180.0) AS any_cross, "
            + "max(CASE WHEN idx = max_idx THEN ux END) - max(CASE WHEN idx = 1 THEN ux END) AS winding, "
            + "avg(y) AS avg_y, min(ux) AS min_ux, max(max_idx) AS n_pts, "
            + "max(CASE WHEN idx = 1 THEN ux END) AS first_ux, "
            + "max(CASE WHEN idx = 1 THEN y END) AS first_y, "
            + "max(CASE WHEN idx = max_idx THEN ux END) AS last_ux "
            + "FROM (SELECT *, max(idx) OVER () AS max_idx FROM unwrapped) u), "
            + "classified AS (SELECT stats.*, "
            + "CASE WHEN stats.any_cross AND abs(stats.winding) >= 180.0 "
            + $"THEN ST_Covers(g.proj, ST_Transform(ST_SetSRID(ST_MakePoint(0.0, CASE WHEN stats.avg_y >= 0.0 THEN 90.0 ELSE -90.0 END), {geoSridText}), {fromSridText})) "
            + "ELSE false END AS covers_pole FROM stats), ";

    private static string BuildPolarRebuildAndClipSql(string geoSridText)
        => "rebuilt AS (SELECT CASE "
            + "WHEN NOT c.any_cross AND NOT c.covers_pole THEN dense.geom "
            + "ELSE (SELECT CASE WHEN ST_IsValid(raw_poly.poly) THEN raw_poly.poly ELSE ST_MakeValid(raw_poly.poly) END FROM ("
            + "SELECT ST_MakePolygon(ST_MakeLine(ring_pts.pt ORDER BY ring_pts.ord)) AS poly FROM ("
            + "SELECT u.idx AS ord, ST_SetSRID(ST_MakePoint("
            + "(CASE WHEN NOT c.covers_pole AND u.idx = c.n_pts THEN c.first_ux ELSE u.ux END) - 360.0 * floor((c.min_ux + 180.0) / 360.0), "
            + $"CASE WHEN NOT c.covers_pole AND u.idx = c.n_pts THEN c.first_y ELSE u.y END), {geoSridText}) AS pt FROM unwrapped u, classified c "
            + "UNION ALL "
            + $"SELECT c.n_pts + 1, ST_SetSRID(ST_MakePoint(c.last_ux - 360.0 * floor((c.min_ux + 180.0) / 360.0), CASE WHEN c.avg_y >= 0.0 THEN 90.0 ELSE -90.0 END), {geoSridText}) FROM classified c WHERE c.covers_pole "
            + "UNION ALL "
            + $"SELECT c.n_pts + 2, ST_SetSRID(ST_MakePoint(c.first_ux - 360.0 * floor((c.min_ux + 180.0) / 360.0), CASE WHEN c.avg_y >= 0.0 THEN 90.0 ELSE -90.0 END), {geoSridText}) FROM classified c WHERE c.covers_pole "
            + "UNION ALL "
            + $"SELECT c.n_pts + 3, ST_SetSRID(ST_MakePoint(c.first_ux - 360.0 * floor((c.min_ux + 180.0) / 360.0), c.first_y), {geoSridText}) FROM classified c WHERE c.covers_pole"
            + ") ring_pts) raw_poly) END AS geom, c.any_cross, c.covers_pole FROM dense, classified c) "
            + "SELECT CASE WHEN NOT rebuilt.any_cross AND NOT rebuilt.covers_pole THEN rebuilt.geom "
            + "ELSE COALESCE((SELECT ST_CollectionHomogenize(ST_Union(parts.part)) FROM ("
            + $"SELECT ST_ClipByBox2D(ST_Translate(rebuilt.geom, turn, 0), ST_MakeEnvelope(-180, -90, 180, 90, {geoSridText})) AS part "
            + "FROM unnest(ARRAY[0, -360, 360]) AS turn) parts WHERE NOT ST_IsEmpty(parts.part)), rebuilt.geom) END FROM rebuilt";

    // Distance and nearest-neighbour filters measure from the whole geometry, so a clip would move or
    // empty their anchor; they keep the plain transform.
    private static bool NeedsAreaOfUseClip(FilterTransform transform)
        => transform.FromSrid != transform.ToSrid
           && transform.ToSrid > 0
           && !GeographicSridClassifier.IsGeographicSrid(transform.ToSrid)
           && !SpatialReferenceExtensions.IsWebMercatorSrid(transform.ToSrid)
           && transform.Relationship is not (SpatialRelationship.WithinDistance
               or SpatialRelationship.BeyondDistance
               or SpatialRelationship.NearestNeighbor);

    private static string ClipToAreaOfUse(string operand, int fromSrid, int toSrid)
    {
        var densify = FilterDensifyDegrees.ToString(CultureInfo.InvariantCulture);
        string clipped;
        string fallback = "f.g";
        if (GeographicSridClassifier.IsGeographicSrid(fromSrid))
        {
            clipped = $"ST_Segmentize(ST_ClipByBox2D(f.g, a.box), {densify})";
        }
        else
        {
            var wgs84 = SpatialReference.WGS84.Wkid.ToString(CultureInfo.InvariantCulture);
            var source = fromSrid.ToString(CultureInfo.InvariantCulture);
            var sourceEdges = "ST_Segmentize(f.g, GREATEST(ST_XMax(f.g) - ST_XMin(f.g), ST_YMax(f.g) - ST_YMin(f.g), 1e-9) / 512)";
            clipped = $"ST_Transform(ST_Segmentize(ST_ClipByBox2D(ST_Transform({sourceEdges}, {wgs84}), a.box), {densify}), {source})";
            fallback = SpatialReferenceExtensions.IsWebMercatorSrid(fromSrid) ? "f.g" : sourceEdges;
        }

        return $"(SELECT CASE WHEN a.box IS NULL THEN {fallback} ELSE {clipped} END "
            + $"FROM (SELECT {operand} AS g) f LEFT JOIN LATERAL ({AreaOfUseBoxSql(toSrid)}) a ON true)";
    }

    // PostGIS 3.4 and later read the area of use from the PROJ database through postgis_srs. Older
    // PostGIS lacks the function, and a direct call would fail the whole statement while it is parsed, so
    // the lookup runs as a dynamic query only when the function exists; otherwise the box is null and the
    // plain transform applies. The box widens by the margin, stays inside the poles unless the area of
    // use itself reaches one, and spans every longitude when the area of use crosses the antimeridian.
    private static string AreaOfUseBoxSql(int srid)
    {
        var margin = AreaOfUseMarginDegrees.ToString(CultureInfo.InvariantCulture);
        var polar = PolarLatitudeLimit.ToString(CultureInfo.InvariantCulture);
        var lookup = "SELECT ST_X(p.point_sw) AS w, ST_Y(p.point_sw) AS s, ST_X(p.point_ne) AS e, ST_Y(p.point_ne) AS n "
            + "FROM spatial_ref_sys r CROSS JOIN LATERAL postgis_srs(r.auth_name::text, r.auth_srid::text) p "
            + $"WHERE r.srid = {srid.ToString(CultureInfo.InvariantCulture)} AND r.auth_name IS NOT NULL "
            + "AND p.point_sw IS NOT NULL AND p.point_ne IS NOT NULL LIMIT 1";
        return "SELECT ST_MakeEnvelope("
            + $"CASE WHEN u.w > u.e OR u.e - u.w + 2 * {margin} >= 360 THEN -180 ELSE GREATEST(u.w - {margin}, -180) END, "
            + $"GREATEST(u.s - {margin}, LEAST(u.s, -{polar})), "
            + $"CASE WHEN u.w > u.e OR u.e - u.w + 2 * {margin} >= 360 THEN 180 ELSE LEAST(u.e + {margin}, 180) END, "
            + $"LEAST(u.n + {margin}, GREATEST(u.n, {polar}))) AS box "
            + $"FROM (SELECT {AreaOfUseOrdinate("w")}, {AreaOfUseOrdinate("s")}, {AreaOfUseOrdinate("e")}, {AreaOfUseOrdinate("n")}"
            + $" FROM (SELECT query_to_xml('{lookup}', false, false, '') AS doc "
            + "WHERE to_regproc('postgis_srs') IS NOT NULL) x) u "
            + "WHERE u.w IS NOT NULL";
    }

    private static string AreaOfUseOrdinate(string name)
        => $"(xpath('/table/row/{name}/text()', x.doc))[1]::text::float8 AS {name}";

    // Tile and feature statements rebuild the same transform for every request. Without a catalog
    // selection the text depends only on the operand and both SRIDs, so each is built once. Target
    // SRIDs come from requests (outSR, crs), so the cache stops growing at a fixed size and builds
    // past it rather than relying on every protocol validating the SRID first.
    internal const int MaxCachedTransforms = 4096;

    private static readonly ConcurrentDictionary<(string Operand, int FromSrid, int ToSrid), string> KnownSridTransforms = new();
    internal static readonly ConcurrentDictionary<(string Operand, int ToSrid), string> RuntimeSridTransforms = new();

    public static string CachedTransformExpression(string operand, int fromSrid, int toSrid)
        => GetOrAddBounded(
            KnownSridTransforms,
            (Operand: operand, FromSrid: fromSrid, ToSrid: toSrid),
            static key => BuildTransformExpression(key.Operand, key.ToSrid, selection: null, key.FromSrid));

    // The cached value while the cache holds fewer than MaxCachedTransforms; past that, a freshly built one.
    internal static string GetOrAddBounded<TKey>(ConcurrentDictionary<TKey, string> cache, TKey key, Func<TKey, string> build)
        where TKey : notnull
    {
        if (cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var built = build(key);
        return cache.Count < MaxCachedTransforms ? cache.GetOrAdd(key, built) : built;
    }

    // Same text as BuildTransformExpression(operand, query.OutputSrid, query.OutputDatumTransformation,
    // query.SpatialReferenceSrid). Pass only column operands (GeometryProcessor.GetGeometryOperand): a plain
    // SRID-pair reprojection then comes from the bounded cache instead of being rebuilt per query; a datum
    // selection or an unknown source SRID still builds.
    public static string TransformToOutputSrid(string operand, FeatureQuery query)
    {
        var toSrid = query.OutputSrid ?? throw new ArgumentException("The query has no output SRID.", nameof(query));
        return query.OutputDatumTransformation is null && query.SpatialReferenceSrid is int sourceSrid
            ? CachedTransformExpression(operand, sourceSrid, toSrid)
            : BuildTransformExpression(operand, toSrid, query.OutputDatumTransformation, query.SpatialReferenceSrid);
    }

    public static string CachedTransformExpressionForRuntimeSrid(string operand, int toSrid)
        => GetOrAddBounded(
            RuntimeSridTransforms,
            (Operand: operand, ToSrid: toSrid),
            static key => BuildTransformExpressionForRuntimeSrid(key.Operand, key.ToSrid));

    public static string BuildTransformExpressionForRuntimeSrid(string operand, int toSrid)
    {
        if (!SpatialReferenceExtensions.IsWebMercatorSrid(toSrid))
        {
            return $"ST_Transform({operand}, {toSrid})";
        }

        var runtimeSrid = "ST_SRID(" + operand + ")";
        var clamped = BuildWebMercatorLatitudeClamp(operand, runtimeSrid);
        return "ST_Transform(CASE WHEN " + runtimeSrid + " IN (" + GeographicSridListLiteral + ") "
            + "THEN " + clamped + " ELSE " + operand + " END, " + toSrid.ToString(CultureInfo.InvariantCulture) + ")";
    }

    internal static readonly string GeographicSridListLiteral = string.Join(
        ", ",
        GeographicSridClassifier.GeographicSrids.Select(static srid => srid.ToString(CultureInfo.InvariantCulture)));

    private static string BuildComposedTransformExpression(
        string operand,
        int toSrid,
        DatumTransformationSelection selection,
        string pipeline,
        int? fromSrid,
        bool needsInner)
    {
        var current = operand;
        if (needsInner)
        {
            var innerOperand = ClampGeographicOperandForWebMercator(current, fromSrid, selection.FromSrid);
            current = $"ST_Transform({innerOperand}, {selection.FromSrid})";
        }

        if (pipeline.Trim().Equals("+proj=noop", StringComparison.Ordinal))
        {
            current = $"ST_SetSRID({current}, {selection.ToSrid})";
        }
        else
        {
            var orientedPipeline = ProjPipelineInverter.Orient(pipeline, selection.TransformForward);
            var pipelineOperand = ClampGeographicOperandForWebMercator(current, selection.FromSrid, selection.ToSrid);
            current = $"ST_TransformPipeline({pipelineOperand}, {QuoteLiteral(orientedPipeline)}, {selection.ToSrid})";
        }

        if (toSrid != selection.ToSrid)
        {
            var outerOperand = ClampGeographicOperandForWebMercator(current, selection.ToSrid, toSrid);
            current = $"ST_Transform({outerOperand}, {toSrid})";
        }

        return current;
    }

    internal static string BuildWebMercatorClipEnvelope(int sourceSrid)
        => BuildWebMercatorClipEnvelope(sourceSrid.ToString(CultureInfo.InvariantCulture));

    private static string BuildWebMercatorClipEnvelope(string sourceSridSql)
    {
        var latitude = WebMercatorMaxLatitudeLiteral;
        return $"ST_MakeEnvelope(-180, -{latitude}, 180, {latitude}, {sourceSridSql})";
    }

    internal static readonly string WebMercatorMaxLatitudeLiteral =
        SpatialConstants.WebMercatorMaxLatitude.ToString("0.#############", CultureInfo.InvariantCulture);

    private static string ClampGeographicOperandForWebMercator(string operand, int? fromSrid, int toSrid)
    {
        if (fromSrid is not int sourceSrid
            || !GeographicSridClassifier.IsGeographicSrid(sourceSrid)
            || !SpatialReferenceExtensions.IsWebMercatorSrid(toSrid))
        {
            return operand;
        }

        return BuildWebMercatorLatitudeClamp(operand, sourceSrid.ToString(CultureInfo.InvariantCulture));
    }

    private static string BuildWebMercatorLatitudeClamp(string operand, string sourceSridSql)
    {
        // A point at ±90 is outside the clip box, so ST_ClipByBox2D deletes it and a
        // point filter matches nothing. Move point ordinates onto the Mercator boundary
        // instead, the same way the in-process projector does. Lines and polygons keep
        // the band intersection so a polar ring does not abort the statement.
        var latitude = WebMercatorMaxLatitudeLiteral;
        var point = ClampPointLatitude(operand, sourceSridSql, latitude);
        var dumpedPoint = ClampPointLatitude("pt.geom", sourceSridSql, latitude);
        return "CASE ST_GeometryType(" + operand + ") "
            + "WHEN 'ST_Point' THEN " + point + " "
            + "WHEN 'ST_MultiPoint' THEN (SELECT ST_Multi(ST_Collect(" + dumpedPoint + ")) FROM ST_Dump(" + operand + ") AS pt) "
            + "ELSE " + ClipToLongitudeRange(operand, BuildWebMercatorClipEnvelope(sourceSridSql)) + " END";
    }

    // Longitude repeats every 360 degrees, so the part of a shape past the antimeridian is moved to
    // the other edge, where a point there projects to. A shape as wide as the world would overlap
    // itself and is only clipped, and so is one that passes 180 by rounding alone (about 1 cm).
    // Clipping drops Z from some parts only on some GEOS versions, and parts of mixed dimension
    // cannot be collected, so the moved parts are two-dimensional.
    private static string ClipToLongitudeRange(string operand, string envelope)
    {
        var (xMin, xMax) = ("ST_XMin(" + operand + ")", "ST_XMax(" + operand + ")");
        var clipped = "ST_ClipByBox2D(" + operand + ", " + envelope + ")";
        return "CASE WHEN (" + xMin + " < -180.0000001 OR " + xMax + " > 180.0000001) AND " + xMax + " - " + xMin + " < 360 "
            + "THEN COALESCE((SELECT ST_CollectionHomogenize(ST_Collect(turned.part)) FROM (SELECT ST_ClipByBox2D(ST_Force2D(ST_Translate("
            + operand + ", turn, 0)), " + envelope + ") AS part FROM unnest(ARRAY[0, -360, 360]) AS turn) AS turned "
            + "WHERE NOT ST_IsEmpty(turned.part)), " + clipped + ") "
            + "ELSE " + clipped + " END";
    }

    // A projection has one place for each longitude, so a shape is moved, or cut at the antimeridian, before
    // it is projected. A shape already in range passes unchanged with its Z and M.
    public static string TurnIntoLongitudeRange(string operand, int sourceSrid)
    {
        var world = FormattableString.Invariant($"ST_MakeEnvelope(-180, -90, 180, 90, {sourceSrid})");
        return UnlessInLongitudeRange(operand, "CASE ST_GeometryType(" + operand + ") "
            + "WHEN 'ST_Point' THEN " + TurnPoint(operand) + " "
            + "WHEN 'ST_MultiPoint' THEN (SELECT ST_Multi(ST_Collect(" + TurnPoint("pt.geom") + ")) FROM ST_Dump(" + operand + ") AS pt) "
            + "ELSE " + ClipToLongitudeRange(operand, world) + " END");
    }

    public static string TurnPointIntoLongitudeRange(string point)
        => UnlessInLongitudeRange(point, TurnPoint(point));

    private static string UnlessInLongitudeRange(string operand, string turned)
        => "CASE WHEN ST_XMin(" + operand + ") >= -180 AND ST_XMax(" + operand + ") <= 180 THEN " + operand + " ELSE " + turned + " END";

    private static string TurnPoint(string point)
        => "ST_Translate(" + point + ", -360 * round(ST_X(" + point + ") / 360), 0)";

    private static string ClampPointLatitude(string point, string sourceSrid, string latitude)
    {
        var y = "LEAST(GREATEST(ST_Y(" + point + "), -" + latitude + "), " + latitude + ")";
        var x = "ST_X(" + point + ")";
        return "CASE ST_Zmflag(" + point + ") "
            + "WHEN 0 THEN ST_SetSRID(ST_MakePoint(" + x + ", " + y + "), " + sourceSrid + ") "
            + "WHEN 1 THEN ST_SetSRID(ST_MakePointM(" + x + ", " + y + ", ST_M(" + point + ")), " + sourceSrid + ") "
            + "WHEN 2 THEN ST_SetSRID(ST_MakePoint(" + x + ", " + y + ", ST_Z(" + point + ")), " + sourceSrid + ") "
            + "ELSE ST_SetSRID(ST_MakePoint(" + x + ", " + y + ", ST_Z(" + point + "), ST_M(" + point + ")), " + sourceSrid + ") END";
    }

    private static string QuoteLiteral(string value)
        => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";
}

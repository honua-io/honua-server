// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Tiles;
using Honua.Db.Postgres.Features.Infrastructure;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;
using CoreParameterizedQuery = Honua.Core.Features.FeatureStore.Domain.ParameterizedQuery;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    public CoreParameterizedQuery BuildH3AggregationQuery(
        int layerId,
        FeatureQuery query,
        H3AggregationQuery h3Query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        GuardVersionedReadSupported(query, "h3-aggregation");
        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();

            // Parameterize resolution for defense-in-depth consistency with tile queries
            var resolutionParam = $"${paramIndex++}";
            parameters.Add(h3Query.Resolution);

            // Build the geometry expression, transforming to WGS 84 (4326) for H3.
            // When SpatialReferenceSrid is null, geometry is assumed already in 4326.
            var geometryOperand = _geometryProcessor.GetGeometryOperand(
                geometryStorageType, DatabaseSchema.GeometryColumn, query.SpatialReferenceSrid);
            var geoExpr = EnsureWgs84(geometryOperand, query.SpatialReferenceSrid);

            // H3 cell index from point geometry (centroid for non-point geometries)
            var h3CellExpr = $"h3_lat_lng_to_cell(ST_Centroid({geoExpr}), {resolutionParam})";

            // Polyfill CTE (optional) — track length so kRing wrapping can split correctly
            var polyfillCteLength = 0;
            if (h3Query.PolyfillGeometry != null)
            {
                var polyfillSrid = h3Query.PolyfillSrid ?? query.SpatialReferenceSrid ?? 4326;
                var polyfillGeomParam = $"${paramIndex++}";
                parameters.Add(h3Query.PolyfillGeometry);

                var polyfillGeom = polyfillSrid != 4326
                    ? $"ST_Transform(ST_SetSRID(ST_GeomFromWKB({polyfillGeomParam}), {polyfillSrid}), 4326)"
                    : $"ST_SetSRID(ST_GeomFromWKB({polyfillGeomParam}), 4326)";

                // Dump polygonal parts and pass exterior + interior rings explicitly so
                // MultiPolygon and holed Polygon inputs never fail the PostgreSQL ::polygon cast.
                sql.Append("WITH polyfill_cells AS (");
                sql.Append(CultureInfo.InvariantCulture,
                    $"SELECT h3_polygon_to_cells(ST_MakePolygon(ST_ExteriorRing(poly.geom))::polygon, ARRAY(SELECT ST_MakePolygon(ST_InteriorRingN(poly.geom, ring_index))::polygon FROM generate_series(1, ST_NumInteriorRings(poly.geom)) AS ring_index), {resolutionParam}) AS cell FROM ST_Dump({polyfillGeom}) AS poly WHERE ST_Dimension(poly.geom) = 2");
                sql.Append(')');
                polyfillCteLength = sql.Length;
                sql.Append(' ');
            }

            // Outer SELECT references pre-computed cell alias from subquery
            sql.Append("SELECT _h3cell::text AS \"cellIndex\"");
            sql.Append(", ST_AsGeoJSON(h3_cell_to_boundary(_h3cell)::geometry) AS \"cellGeometry\"");

            AppendH3AggregationColumns(sql, h3Query, ref paramIndex, parameters);

            // Inner subquery: compute cell once per row, carry all columns for statistics
            sql.Append(CultureInfo.InvariantCulture,
                $" FROM (SELECT *, {h3CellExpr} AS _h3cell FROM {_tableName}");
            sql.Append(CultureInfo.InvariantCulture,
                $" WHERE {DatabaseSchema.LayerIdColumn} = $1");

            AppendWhereClause(sql, query, ref paramIndex, parameters);
            AppendTemporalFilter(sql, query, ref paramIndex, parameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);

            // Filter out NULL geometries
            sql.Append(CultureInfo.InvariantCulture,
                $" AND {DatabaseSchema.GeometryColumn} IS NOT NULL");
            sql.Append(") _src");

            // Polyfill filter on pre-computed cell
            if (h3Query.PolyfillGeometry != null)
            {
                sql.Append(" WHERE _h3cell IN (SELECT cell FROM polyfill_cells)");
            }

            // GROUP BY pre-computed cell
            sql.Append(" GROUP BY _h3cell");

            if (h3Query.KRingDistance.HasValue && h3Query.KRingDistance.Value > 0)
            {
                // Wrap entire query to expand each result cell to its k-ring neighbors.
                // When polyfill is active, the inner SQL already starts with
                // "WITH polyfill_cells AS (...)" so we must emit comma-separated CTEs
                // instead of nesting WITH clauses (which is invalid PostgreSQL syntax).
                var innerSql = sql.ToString();
                sql.Clear();

                if (polyfillCteLength > 0)
                {
                    // Inner SQL is "WITH polyfill_cells AS (...) SELECT ...".
                    // Split at the tracked CTE boundary to produce comma-separated CTEs:
                    // WITH polyfill_cells AS (...), aggregated AS (SELECT ...)
                    var ctePrefix = innerSql[..polyfillCteLength];
                    var mainQuery = innerSql[(polyfillCteLength + 1)..]; // +1 for trailing space
                    sql.Append(ctePrefix);
                    sql.Append(", aggregated AS (");
                    sql.Append(mainQuery);
                }
                else
                {
                    sql.Append("WITH aggregated AS (");
                    sql.Append(innerSql);
                }

                var kRingParam = $"${paramIndex++}";
                parameters.Add(h3Query.KRingDistance.Value);

                // Expand each aggregated cell to its k-ring neighbors using LATERAL,
                // then GROUP BY neighbor to deduplicate cells that appear in
                // multiple source cells' neighborhoods. Statistics are re-aggregated
                // with type-appropriate functions (SUM for counts/sums, MIN/MAX
                // preserved, AVG approximated as average-of-averages).
                sql.Append(") SELECT neighbor::text AS \"cellIndex\"");
                sql.Append(", ST_AsGeoJSON(h3_cell_to_boundary(neighbor)::geometry) AS \"cellGeometry\"");
                AppendH3KRingReaggregate(sql, h3Query);
                sql.Append(CultureInfo.InvariantCulture,
                    $" FROM aggregated a, LATERAL h3_grid_disk(a.\"cellIndex\"::h3index, {kRingParam}) AS neighbor");
                sql.Append(" GROUP BY neighbor");

                // Apply max-cells limit to the kRing-expanded result
                if (h3Query.MaxCells.HasValue && h3Query.MaxCells.Value > 0)
                {
                    var maxCellsParam = $"${paramIndex}";
                    parameters.Add(h3Query.MaxCells.Value);
                    sql.Append(CultureInfo.InvariantCulture, $" LIMIT {maxCellsParam}");
                }
            }
            else
            {
                // ORDER BY count descending for useful default ordering
                // (only on the non-k-ring path; inside a CTE it would be ignored by PostgreSQL)
                sql.Append(" ORDER BY COUNT(*) DESC");

                // Apply max-cells limit to prevent unbounded result sets at high resolutions
                if (h3Query.MaxCells.HasValue && h3Query.MaxCells.Value > 0)
                {
                    var maxCellsParam = $"${paramIndex}";
                    parameters.Add(h3Query.MaxCells.Value);
                    sql.Append(CultureInfo.InvariantCulture, $" LIMIT {maxCellsParam}");
                }
            }

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    public CoreParameterizedQuery BuildH3TileQuery(
        int layerId,
        int x,
        int y,
        int z,
        int resolution,
        FeatureQuery? query,
        Core.Features.Tiles.TileOptions tileOptions,
        Core.Configuration.TileLimits tileLimits,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        GuardVersionedReadSupported(query, "h3-tile");
        var sql = _stringBuilderPool.Get();
        try
        {
            var parameters = new List<object>();

            var tileExtent = tileOptions.TileExtent > 0 ? tileOptions.TileExtent : 4096;
            var tileBounds = TileMath.GetTileBounds(x, y, z);
            var tileWidth = tileBounds.XMax - tileBounds.XMin;
            var bufferMapUnits = tileOptions.TileBuffer > 0
                ? (tileOptions.TileBuffer / (double)tileExtent) * tileWidth
                : 0d;

            parameters.Add(layerId);     // $1
            parameters.Add(z);           // $2
            parameters.Add(x);           // $3
            parameters.Add(y);           // $4
            parameters.Add(bufferMapUnits); // $5
            parameters.Add(tileExtent);  // $6
            parameters.Add(tileOptions.TileBuffer); // $7
            parameters.Add(resolution);  // $8
            var paramIndex = 9;

            var tileEnvelope = "ST_TileEnvelope($2, $3, $4)";
            // Clamp the buffered Web Mercator envelope to the valid EPSG:3857 world extent
            // so low-zoom (z=0..2) transforms to geographic layers cannot exceed +/-180/+/-90.
            var tileEnvelopeWithBuffer = $"ST_Intersection(ST_Expand({tileEnvelope}, $5), ST_TileEnvelope(0, 0, 0))";

            // Build source geometry expression, transforming to WGS 84 (4326) for H3.
            // When SpatialReferenceSrid is null, geometry is assumed already in 4326.
            var geometryOperand = _geometryProcessor.GetGeometryOperand(
                geometryStorageType, "f.geometry", query?.SpatialReferenceSrid);
            var tileArea = DatumOutputSelection.AreaForTile(
                tileBounds.XMin, tileBounds.YMin, tileBounds.XMax, tileBounds.YMax, 3857);
            var geoExpr = EnsureWgs84(geometryOperand, query?.SpatialReferenceSrid, tileArea);

            // H3 cell computed once per row in inner subquery
            var h3CellExpr = $"h3_lat_lng_to_cell(ST_Centroid({geoExpr}), $8)";

            // Filter envelope in source SRID for index use.
            // When the layer SRID is known and differs from Web Mercator (3857),
            // transform the tile envelope into the layer's CRS so the && bbox
            // filter can use the spatial index. When SRID is unknown, assume
            // WGS 84 (consistent with EnsureWgs84) and transform accordingly.
            var tileEnvelopeForFilter = tileEnvelopeWithBuffer;
            if (query.HasValue && query.Value.SpatialReferenceSrid.HasValue)
            {
                var layerSrid = query.Value.SpatialReferenceSrid.Value;
                if (layerSrid != 3857)
                {
                    tileEnvelopeForFilter = $"ST_Transform({tileEnvelopeWithBuffer}, {layerSrid})";
                }
            }
            else
            {
                // No SRID available — EnsureWgs84 assumes 4326, so transform
                // the tile envelope to match for a correct bbox comparison.
                tileEnvelopeForFilter = $"ST_Transform({tileEnvelopeWithBuffer}, 4326)";
            }

            var h3BoundaryWebMercator = DatumTransformSql.CachedTransformExpression(
                "ST_SetSRID(h3_cell_to_boundary(_h3cell)::geometry, 4326)", 4326, 3857);

            // Outer MVT aggregation; middle layer groups by cell; inner subquery computes cell once
            sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT ST_AsMVT(tile, 'h3', $6, 'geom') AS mvt
            FROM (
                SELECT
                    _h3cell::text AS cell_index,
                    COUNT(*) AS feature_count,
                    ST_AsMVTGeom(
                        {h3BoundaryWebMercator},
                        {tileEnvelope},
                        $6,
                        $7
                    ) AS geom
                FROM (
                    SELECT {h3CellExpr} AS _h3cell
                    FROM {_tableName} f
                    WHERE {DatabaseSchema.LayerIdColumn} = $1");

            sql.Append(CultureInfo.InvariantCulture,
                $" AND f.{DatabaseSchema.GeometryColumn} IS NOT NULL");
            sql.Append(CultureInfo.InvariantCulture,
                $" AND {geometryOperand} && {tileEnvelopeForFilter}");

            if (query.HasValue)
            {
                AppendWhereClause(sql, query.Value, ref paramIndex, parameters);
                AppendTemporalFilter(sql, query.Value, ref paramIndex, parameters);
                AppendSpatialFilter(sql, query.Value, geometryStorageType, ref paramIndex, parameters);
            }

            sql.Append(") _src");
            sql.Append(CultureInfo.InvariantCulture,
                $" GROUP BY _h3cell");

            // Limit the number of aggregated H3 cells per tile (not source rows).
            // Applied after GROUP BY so that counts per cell remain accurate.
            if (tileLimits.MaxFeaturesPerTile > 0)
            {
                var limitParam = $"${paramIndex}";
                parameters.Add(tileLimits.MaxFeaturesPerTile);
                sql.Append(CultureInfo.InvariantCulture, $" ORDER BY _h3cell LIMIT {limitParam}");
            }

            sql.Append(") AS tile WHERE geom IS NOT NULL");

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    private static string EnsureWgs84(string geometryOperand, int? sourceSrid, DatumAreaEnvelope? area = null)
    {
        if (sourceSrid is int from && from != 4326)
        {
            return DatumTransformSql.BuildTransformExpression(
                geometryOperand,
                4326,
                DatumOutputSelection.Resolve(DatumCatalog.Shared, from, 4326, area),
                from);
        }

        // SRID is null (unknown) or already 4326 — pass through unchanged.
        // Null-SRID layers are assumed WGS 84 by convention; misconfigured
        // layers (non-4326 data without SRID) will index into wrong H3 cells.
        return geometryOperand;
    }

    private static void AppendH3AggregationColumns(
        System.Text.StringBuilder sql,
        H3AggregationQuery h3Query,
        ref int paramIndex,
        List<object> parameters)
    {
        if (h3Query.SummaryDefinitions.HasValue && !h3Query.SummaryDefinitions.Value.IsDefaultOrEmpty)
        {
            foreach (var summary in h3Query.SummaryDefinitions.Value)
            {
                AppendH3SummaryColumn(sql, summary, ref paramIndex, parameters);
            }

            return;
        }

        AppendH3StatisticsColumns(sql, h3Query);
    }

    private static void AppendH3StatisticsColumns(System.Text.StringBuilder sql, H3AggregationQuery h3Query)
    {
        if (h3Query.OutStatistics.HasValue && !h3Query.OutStatistics.Value.IsDefaultOrEmpty)
        {
            foreach (var stat in h3Query.OutStatistics.Value)
            {
                if (!IsValidFieldName(stat.OnStatisticField))
                {
                    throw new ArgumentException($"Invalid statistic field name: {stat.OnStatisticField}");
                }

                if (!IsValidOutputAlias(stat.OutStatisticFieldName))
                {
                    throw new ArgumentException($"Invalid output statistic field name: {stat.OutStatisticFieldName}");
                }

                var statFieldExpr = GetFieldExpression(stat.OnStatisticField);
                var aggregateExpr = BuildAggregateExpression(stat.StatisticType, statFieldExpr, stat.FieldType);
                sql.Append(CultureInfo.InvariantCulture,
                    $", {aggregateExpr} AS {SanitizeAlias(stat.OutStatisticFieldName)}");
            }
        }
        else
        {
            sql.Append(CultureInfo.InvariantCulture,
                $", COUNT({DatabaseSchema.ObjectIdColumn}) AS \"count\"");
        }
    }

    private static void AppendH3SummaryColumn(
        System.Text.StringBuilder sql,
        SpatialAggregationSummaryDefinition summary,
        ref int paramIndex,
        List<object> parameters)
    {
        if (string.IsNullOrWhiteSpace(summary.Id))
        {
            throw new ArgumentException("Spatial aggregation summary id is required.", nameof(summary));
        }

        switch (summary.Kind)
        {
            case SpatialAggregationSummaryKind.Count:
            case SpatialAggregationSummaryKind.Sum:
            case SpatialAggregationSummaryKind.Avg:
            case SpatialAggregationSummaryKind.Min:
            case SpatialAggregationSummaryKind.Max:
                AppendH3MetricSummaryColumn(sql, summary);
                return;
            case SpatialAggregationSummaryKind.Category:
                AppendH3CategorySummaryColumn(sql, summary, ref paramIndex, parameters);
                return;
            case SpatialAggregationSummaryKind.Histogram:
                AppendH3HistogramSummaryColumn(sql, summary);
                return;
            case SpatialAggregationSummaryKind.Range:
                AppendH3RangeSummaryColumn(sql, summary, ref paramIndex, parameters);
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(summary), summary.Kind, "Unsupported spatial aggregation summary kind.");
        }
    }

    private static void AppendH3MetricSummaryColumn(
        System.Text.StringBuilder sql,
        SpatialAggregationSummaryDefinition summary)
    {
        var aggregateExpr = summary.Kind == SpatialAggregationSummaryKind.Count && string.IsNullOrWhiteSpace(summary.Field)
            ? $"COUNT({DatabaseSchema.ObjectIdColumn})"
            : BuildAggregateExpression(ToStatisticType(summary.Kind), GetRequiredSummaryFieldExpression(summary), summary.FieldType);

        sql.Append(CultureInfo.InvariantCulture, $", {aggregateExpr} AS {SanitizeAlias(summary.Id)}");
    }

    private static void AppendH3CategorySummaryColumn(
        System.Text.StringBuilder sql,
        SpatialAggregationSummaryDefinition summary,
        ref int paramIndex,
        List<object> parameters)
    {
        var fieldExpr = GetRequiredSummaryFieldExpression(summary);
        var fieldTextExpr = $"({fieldExpr})::text";
        var buckets = summary.CategoryBuckets.GetValueOrDefault();
        var bucketPredicates = new List<string>(buckets.IsDefaultOrEmpty ? 0 : buckets.Length);

        sql.Append(", jsonb_build_object('kind', 'category', 'buckets', ");
        if (buckets.IsDefaultOrEmpty)
        {
            sql.Append("jsonb_build_array()");
        }
        else
        {
            sql.Append("jsonb_build_array(");
            for (var i = 0; i < buckets.Length; i++)
            {
                if (i > 0)
                {
                    sql.Append(", ");
                }

                var valueParam = $"${paramIndex++}";
                parameters.Add(buckets[i].Value);
                bucketPredicates.Add($"{fieldTextExpr} = {valueParam}::text");

                sql.Append(CultureInfo.InvariantCulture,
                    $"jsonb_build_object('value', {valueParam}::text");
                if (!string.IsNullOrWhiteSpace(buckets[i].Label))
                {
                    var labelParam = $"${paramIndex++}";
                    parameters.Add(buckets[i].Label!);
                    sql.Append(CultureInfo.InvariantCulture, $", 'label', {labelParam}::text");
                }

                sql.Append(CultureInfo.InvariantCulture,
                    $", 'count', COUNT(*) FILTER (WHERE {fieldTextExpr} = {valueParam}::text))");
            }
            sql.Append(')');
        }

        sql.Append(CultureInfo.InvariantCulture,
            $", 'otherCount', COUNT(*) FILTER (WHERE {fieldTextExpr} IS NOT NULL");
        foreach (var predicate in bucketPredicates)
        {
            sql.Append(CultureInfo.InvariantCulture, $" AND NOT ({predicate})");
        }
        sql.Append(')');
        sql.Append(CultureInfo.InvariantCulture,
            $", 'nullCount', COUNT(*) FILTER (WHERE {fieldExpr} IS NULL))::text AS {SanitizeAlias(summary.Id)}");
    }

    private static (double Min, double Max, int Bins, double Width) ResolveHistogramBounds(
        SpatialAggregationSummaryDefinition summary)
    {
        var bins = summary.HistogramBins.GetValueOrDefault(10);
        var min = summary.HistogramMin;
        var max = summary.HistogramMax;
        if (bins <= 0 || !min.HasValue || !max.HasValue || !double.IsFinite(min.Value) ||
            !double.IsFinite(max.Value) || min.Value >= max.Value)
        {
            throw new ArgumentException("Histogram summaries require finite min/max bounds and a positive bin count.", nameof(summary));
        }

        var width = (max.Value - min.Value) / bins;
        if (!double.IsFinite(width) || width <= 0)
        {
            throw new ArgumentException("Histogram bounds produce a non-finite bucket width.", nameof(summary));
        }

        return (min.Value, max.Value, bins, width);
    }

    private static void AppendH3HistogramSummaryColumn(
        System.Text.StringBuilder sql,
        SpatialAggregationSummaryDefinition summary)
    {
        var (min, max, bins, width) = ResolveHistogramBounds(summary);
        var fieldExpr = GetRequiredSummaryFieldExpression(summary);
        var numericExpr = BuildNullableNumericExpression(fieldExpr);

        sql.Append(", jsonb_build_object('kind', 'histogram', 'buckets', jsonb_build_array(");
        for (var i = 0; i < bins; i++)
        {
            if (i > 0)
            {
                sql.Append(", ");
            }

            var lower = min + (width * i);
            var upper = i == bins - 1 ? max : min + (width * (i + 1));
            var lowerLiteral = lower.ToString("R", CultureInfo.InvariantCulture);
            var upperLiteral = upper.ToString("R", CultureInfo.InvariantCulture);
            var upperOperator = i == bins - 1 ? "<=" : "<";
            var includeMax = i == bins - 1 ? "true" : "false";

            sql.Append(CultureInfo.InvariantCulture,
                $"jsonb_build_object('min', {lowerLiteral}, 'max', {upperLiteral}, 'count', COUNT(*) FILTER (WHERE {numericExpr} >= {lowerLiteral} AND {numericExpr} {upperOperator} {upperLiteral}), 'includeMin', true, 'includeMax', {includeMax})");
        }

        sql.Append(CultureInfo.InvariantCulture, $"))::text AS {SanitizeAlias(summary.Id)}");
    }

    private static void AppendH3RangeSummaryColumn(
        System.Text.StringBuilder sql,
        SpatialAggregationSummaryDefinition summary,
        ref int paramIndex,
        List<object> parameters)
    {
        var ranges = summary.Ranges.GetValueOrDefault();
        if (ranges.IsDefaultOrEmpty)
        {
            throw new ArgumentException("Range summaries require at least one range.", nameof(summary));
        }

        var fieldExpr = GetRequiredSummaryFieldExpression(summary);
        var numericExpr = BuildNullableNumericExpression(fieldExpr);

        sql.Append(", jsonb_build_object('kind', 'range', 'buckets', jsonb_build_array(");
        for (var i = 0; i < ranges.Length; i++)
        {
            if (i > 0)
            {
                sql.Append(", ");
            }

            var range = ranges[i];
            var idParam = $"${paramIndex++}";
            parameters.Add(range.Id);
            sql.Append(CultureInfo.InvariantCulture,
                $"jsonb_build_object('id', {idParam}::text");

            if (!string.IsNullOrWhiteSpace(range.Label))
            {
                var labelParam = $"${paramIndex++}";
                parameters.Add(range.Label!);
                sql.Append(CultureInfo.InvariantCulture, $", 'label', {labelParam}::text");
            }

            if (range.Min.HasValue)
            {
                ValidateFiniteRangeBound(range.Min.Value, nameof(summary));
                sql.Append(CultureInfo.InvariantCulture,
                    $", 'min', {range.Min.Value.ToString("R", CultureInfo.InvariantCulture)}");
            }

            if (range.Max.HasValue)
            {
                ValidateFiniteRangeBound(range.Max.Value, nameof(summary));
                sql.Append(CultureInfo.InvariantCulture,
                    $", 'max', {range.Max.Value.ToString("R", CultureInfo.InvariantCulture)}");
            }

            var includeMin = range.IncludeMin.GetValueOrDefault(true);
            var includeMax = range.IncludeMax.GetValueOrDefault(false);
            sql.Append(CultureInfo.InvariantCulture,
                $", 'includeMin', {(includeMin ? "true" : "false")}, 'includeMax', {(includeMax ? "true" : "false")}");

            sql.Append(CultureInfo.InvariantCulture,
                $", 'count', COUNT(*) FILTER (WHERE {BuildNumericRangePredicate(numericExpr, range)}))");
        }

        sql.Append(CultureInfo.InvariantCulture, $"))::text AS {SanitizeAlias(summary.Id)}");
    }

    private static string GetRequiredSummaryFieldExpression(SpatialAggregationSummaryDefinition summary)
    {
        if (string.IsNullOrWhiteSpace(summary.Field))
        {
            throw new ArgumentException($"Summary '{summary.Id}' requires a field.", nameof(summary));
        }

        if (!IsValidFieldName(summary.Field))
        {
            throw new ArgumentException($"Invalid summary field name: {summary.Field}", nameof(summary));
        }

        return GetFieldExpression(summary.Field);
    }

    private static string BuildNumericRangePredicate(string numericExpr, SpatialAggregationRangeBucketDefinition range)
    {
        var parts = new List<string>(2);
        if (range.Min.HasValue)
        {
            ValidateFiniteRangeBound(range.Min.Value, nameof(range));
            var op = range.IncludeMin.GetValueOrDefault(true) ? ">=" : ">";
            parts.Add(string.Create(CultureInfo.InvariantCulture,
                $"{numericExpr} {op} {range.Min.Value.ToString("R", CultureInfo.InvariantCulture)}"));
        }

        if (range.Max.HasValue)
        {
            ValidateFiniteRangeBound(range.Max.Value, nameof(range));
            var op = range.IncludeMax.GetValueOrDefault(false) ? "<=" : "<";
            parts.Add(string.Create(CultureInfo.InvariantCulture,
                $"{numericExpr} {op} {range.Max.Value.ToString("R", CultureInfo.InvariantCulture)}"));
        }

        return parts.Count == 0 ? "TRUE" : string.Join(" AND ", parts);
    }

    private static void ValidateFiniteRangeBound(double value, string paramName)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentException("Range bucket bounds must be finite numbers.", paramName);
        }
    }

    private static StatisticType ToStatisticType(SpatialAggregationSummaryKind kind) => kind switch
    {
        SpatialAggregationSummaryKind.Count => StatisticType.Count,
        SpatialAggregationSummaryKind.Sum => StatisticType.Sum,
        SpatialAggregationSummaryKind.Avg => StatisticType.Avg,
        SpatialAggregationSummaryKind.Min => StatisticType.Min,
        SpatialAggregationSummaryKind.Max => StatisticType.Max,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Summary kind is not a metric statistic.")
    };

    private static void AppendH3KRingReaggregate(System.Text.StringBuilder sql, H3AggregationQuery h3Query)
    {
        if (h3Query.SummaryDefinitions.HasValue && !h3Query.SummaryDefinitions.Value.IsDefaultOrEmpty)
        {
            foreach (var summary in h3Query.SummaryDefinitions.Value)
            {
                var alias = SanitizeAlias(summary.Id);
                var outerAgg = summary.Kind is SpatialAggregationSummaryKind.Category
                    or SpatialAggregationSummaryKind.Histogram
                    or SpatialAggregationSummaryKind.Range
                    ? "MAX"
                    : GetKRingReaggregateFunction(ToStatisticType(summary.Kind));
                sql.Append(CultureInfo.InvariantCulture,
                    $", {outerAgg}(a.{alias}) AS {alias}");
            }
        }
        else if (h3Query.OutStatistics.HasValue && !h3Query.OutStatistics.Value.IsDefaultOrEmpty)
        {
            foreach (var stat in h3Query.OutStatistics.Value)
            {
                var outerAgg = GetKRingReaggregateFunction(stat.StatisticType);
                var alias = SanitizeAlias(stat.OutStatisticFieldName);
                sql.Append(CultureInfo.InvariantCulture,
                    $", {outerAgg}(a.{alias}) AS {alias}");
            }
        }
        else
        {
            sql.Append(", SUM(a.\"count\") AS \"count\"");
        }
    }

    private static string GetKRingReaggregateFunction(StatisticType statisticType) => statisticType switch
    {
        StatisticType.Count => "SUM",
        StatisticType.Sum => "SUM",
        StatisticType.Min => "MIN",
        StatisticType.Max => "MAX",
        // Average-of-averages is an approximation; exact weighted average
        // would require carrying per-cell counts which adds query complexity.
        // For the visualization-oriented kRing use case this is acceptable.
        StatisticType.Avg => "AVG",
        // Stddev/Var: AVG-of-stddevs (or variances) is NOT a valid pooled
        // statistic — the correct formula needs per-cell counts and means.
        // Used here as a rough central-tendency proxy for visualization only.
        StatisticType.Stddev => "AVG",
        StatisticType.Var => "AVG",
        _ => "SUM"
    };
}

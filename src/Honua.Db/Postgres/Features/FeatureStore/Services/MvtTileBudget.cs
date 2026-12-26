// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Tiles;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// A bounded tile encoding retry. Retries remove optional attributes before increasing
// topology-preserving simplification for lines/polygons, or applying spatial grid thinning
// and bounded sampling for dense point tiles.
internal readonly record struct MvtTileBudgetStep(int Index, double SimplifyScale, bool OmitAttributes)
{
    public static MvtTileBudgetStep Full { get; } = new(0, 1d, false);

    // Where a tile already known to hold more points than DensePointThreshold starts: encoding every
    // point first would only be refused, so the first pass keeps one point per 64 x 64 screen cell.
    public static MvtTileBudgetStep DensePoint { get; } = new(3, 0d, true) { PointFeatureCap = 4_096, PointGridCells = 64 };

    public const int DensePointThreshold = 16_384;

    // A planner estimate this far past the threshold classifies a tile as dense without counting its rows.
    public const int EstimatedDensePointRows = 2 * DensePointThreshold;

    // Not an encoding pass: the query counts the tile's points up to one past DensePointThreshold.
    public static MvtTileBudgetStep DensityProbe { get; } = new(-1, 0d, true);

    public bool IsFull => Index == 0;

    public string Strategy => this switch
    {
        { IsFull: true } => "full",
        { PointGridCells: int cells and > 0 } => FormattableString.Invariant($"point-grid-{cells}"),
        { SimplifyScale: > 0 } => FormattableString.Invariant($"simplified-{SimplifyScale}"),
        _ => "attributes-omitted"
    };

    public int? PointFeatureCap { get; init; }

    public int? PointGridCells { get; init; }

    public bool HasPointThinning => PointFeatureCap is > 0 || PointGridCells is > 0;

    public MvtTileBudgetStep? Next() => Index switch
    {
        0 => new MvtTileBudgetStep(1, 0d, true),
        1 => new MvtTileBudgetStep(2, 4d, true),
        2 => new MvtTileBudgetStep(3, 8d, true),
        3 => new MvtTileBudgetStep(4, 16d, true),
        4 => new MvtTileBudgetStep(5, 32d, true),
        5 => new MvtTileBudgetStep(6, 64d, true),
        _ => null
    };

    // Simplification cannot shrink a point tile, so dense point tiles thin progressively
    // by screen-space grid resolution and deterministic feature cap after omitting attributes.
    public MvtTileBudgetStep? NextPointStep() => Index switch
    {
        0 => new MvtTileBudgetStep(1, 0d, true),
        1 => new MvtTileBudgetStep(2, 0d, true) { PointFeatureCap = 16_384, PointGridCells = 128 },
        2 => new MvtTileBudgetStep(3, 0d, true) { PointFeatureCap = 4_096, PointGridCells = 64 },
        3 => new MvtTileBudgetStep(4, 0d, true) { PointFeatureCap = 1_024, PointGridCells = 32 },
        4 => new MvtTileBudgetStep(5, 0d, true) { PointFeatureCap = 256, PointGridCells = 16 },
        5 => new MvtTileBudgetStep(6, 0d, true) { PointFeatureCap = 64, PointGridCells = 8 },
        _ => null
    };
}

internal readonly record struct MvtGeometryEncoding(string Envelope, string Extent, string Buffer);

internal readonly record struct MvtPointGridSpec(string GeometryExpression, TileBounds Bounds, int GridCells);

internal enum PointTileDensity
{
    NotPointColumn,
    Sparse,
    Dense
}

// SQL fragments for a budget pass. The full pass reproduces the existing simplification
// rule so a tile that already fits retains its geometry and attributes.
internal static class MvtTileBudget
{
    // A tile denser than the feature cap keeps a sample spread evenly over its features. Object ids follow
    // import order, not space, so the lowest ids would fill one part of the tile and leave the rest blank.
    // The id's hash orders the sample independently of import order and is the same on every request.
    internal static string ThinningOrder(string objectIdExpression)
        => $"hashint8(({objectIdExpression})::bigint), {objectIdExpression}";

    internal static int EffectiveFeatureLimit(int configuredMaxFeatures, MvtTileBudgetStep step)
    {
        if (step.PointFeatureCap is int pointCap && pointCap > 0)
        {
            return configuredMaxFeatures > 0
                ? Math.Min(configuredMaxFeatures, pointCap)
                : pointCap;
        }

        return configuredMaxFeatures;
    }

    internal static (string CellX, string CellY)? BuildPointGridCellExpressions(
        MvtPointGridSpec grid,
        Func<double, string> parameter)
    {
        var width = grid.Bounds.XMax - grid.Bounds.XMin;
        var height = grid.Bounds.YMax - grid.Bounds.YMin;
        if (grid.GridCells <= 0 || width <= 0 || height <= 0)
        {
            return null;
        }

        var minX = parameter(grid.Bounds.XMin);
        var minY = parameter(grid.Bounds.YMin);
        var cellX = parameter(width / grid.GridCells);
        var cellY = parameter(height / grid.GridCells);
        return (
            $"floor((ST_XMin({grid.GeometryExpression}) - {minX}) / {cellX})::bigint",
            $"floor((ST_YMin({grid.GeometryExpression}) - {minY}) / {cellY})::bigint");
    }

    // One row per screen cell of the tile's filter envelope, in the CRS of the indexed geometry, so each cell
    // is answered by one GiST nearest-neighbour probe instead of a scan of every point in the tile.
    // One point per cell, so the grid shrinks until its cell count fits the feature limit.
    internal static string PointSampleCells(string filterEnvelope, int gridCells, int featureLimit)
    {
        var side = featureLimit > 0 ? Math.Clamp((int)Math.Sqrt(featureLimit), 1, gridCells) : gridCells;
        var cells = side.ToString(CultureInfo.InvariantCulture);
        var lastCell = (side - 1).ToString(CultureInfo.InvariantCulture);
        return $"""
            (SELECT ST_MakeEnvelope(
                    _grid.xmin + _i * _grid.width, _grid.ymin + _j * _grid.height,
                    _grid.xmin + (_i + 1) * _grid.width, _grid.ymin + (_j + 1) * _grid.height, _grid.srid) AS cell
             FROM (SELECT ST_XMin(_e) AS xmin, ST_YMin(_e) AS ymin,
                          (ST_XMax(_e) - ST_XMin(_e)) / {cells} AS width, (ST_YMax(_e) - ST_YMin(_e)) / {cells} AS height,
                          ST_SRID(_e) AS srid
                   FROM (SELECT ST_Envelope({filterEnvelope}) AS _e) AS _extent) AS _grid,
                  generate_series(0, {lastCell}) AS _i,
                  generate_series(0, {lastCell}) AS _j) AS _cell
            """;
    }

    // The point nearest the cell centre represents the cell, so the same data always yields the same tile.
    internal static string PointSampleCellPick(string indexedGeometry)
        => $" AND {indexedGeometry} && _cell.cell ORDER BY {indexedGeometry} <-> ST_Centroid(_cell.cell) LIMIT 1";

    // Map-unit simplification distance for a pass. Full fidelity, and a pass with no
    // simplify scale, return 0 and the caller keeps the geometry it already had.
    // useWebMercatorZoomFloor is true only for the built-in Web Mercator
    // pyramid, where the zoom table is a lower bound. Operator-defined gridsets pass false
    // so the tolerance is that tile's own resolution.
    internal static double Tolerance(
        int zoom,
        double tileSpan,
        int tileExtent,
        bool geographic,
        MvtTileBudgetStep step,
        bool useWebMercatorZoomFloor = true)
    {
        if (step.IsFull || tileSpan <= 0 || step.SimplifyScale <= 0)
        {
            return 0;
        }

        var tileUnit = TileUnit(tileSpan, tileExtent);
        var zoomTolerance = geographic || !useWebMercatorZoomFloor
            ? 0d
            : TileMath.GetSimplificationTolerance(zoom);
        return Math.Max(zoomTolerance, tileUnit) * step.SimplifyScale;
    }

    private static double TileUnit(double tileSpan, int tileExtent)
        => tileExtent > 0 ? tileSpan / tileExtent : tileSpan;

    // Each feature is simplified on its own, so the full pass never moves a vertex further than one
    // tile grid cell: ST_AsMVTGeom then snaps the vertices of a shared polygon edge to the same cells
    // in both neighbours instead of opening slivers between them. Retries trade that for size.
    internal static string ApplySimplification(
        string geometrySql,
        MvtTileBudgetStep step,
        bool geographic,
        int zoom,
        double tileSpan,
        int tileExtent,
        int simplifyZoom,
        Func<double, string> parameter)
    {
        if (step.IsFull)
        {
            if (geographic || zoom > simplifyZoom)
            {
                return geometrySql;
            }

            var tolerance = tileSpan > 0
                ? Math.Min(TileMath.GetSimplificationTolerance(zoom), TileUnit(tileSpan, tileExtent))
                : 0d;
            if (tolerance <= 0)
            {
                return geometrySql;
            }

            return $"ST_SimplifyPreserveTopology(ST_Force2D({geometrySql}), {parameter(tolerance)})";
        }

        return Generalize(geometrySql, Tolerance(zoom, tileSpan, tileExtent, geographic, step), parameter);
    }

    // Topology-preserving simplification without snapping away small geometries.
    // Vector tiles are 2D; drop Z/M first so a missing (NaN) measure does not fail simplification.
    internal static string Generalize(string geometrySql, double tolerance, Func<double, string> parameter)
        => tolerance <= 0
            ? geometrySql
            : $"ST_SimplifyPreserveTopology(ST_Force2D({geometrySql}), {parameter(tolerance)})";

    // Keep the original visibility set: simplification must neither add nor remove a feature.
    internal static string EncodeGeometry(string geometrySql, string originalSql, MvtGeometryEncoding encoding)
    {
        var encoded = $"ST_AsMVTGeom({geometrySql}, {encoding.Envelope}, {encoding.Extent}, {encoding.Buffer})";
        if (geometrySql == originalSql)
        {
            return encoded;
        }

        var original = $"ST_AsMVTGeom({originalSql}, {encoding.Envelope}, {encoding.Extent}, {encoding.Buffer})";
        return $"CASE WHEN {original} IS NULL THEN NULL ELSE COALESCE({encoded}, {original}) END";
    }
}

// Re-encodes a vector tile with progressively stricter passes until it fits the byte budget.
// A pass that already fits is returned immediately. An empty retry is not a fit.
// Exhausting the bounded ladder refuses the tile instead of returning a feature subset.
// A genuinely empty first pass still returns no tile.
internal readonly record struct MvtTileBudgetRead<TQuery>(
    long MaxTileSize,
    Func<MvtTileBudgetStep, TQuery> Build,
    Func<TQuery, long, CancellationToken, Task<PooledTileData?>> Execute)
{
    internal Func<CancellationToken, Task<PointTileDensity>>? ProbePointTile { get; init; }

    // No deeper tile shows the points a dense pass leaves out, so the deepest zoom tries every point first.
    internal bool AtDeepestZoom { get; init; }
}

internal static class MvtTileBudgetFitter
{
    internal static Task<byte[]?> ReadAsync<TQuery>(
        long maxTileSize,
        Func<MvtTileBudgetStep, TQuery> build,
        Func<TQuery, long, CancellationToken, Task<byte[]?>> execute,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(execute);
        var read = new MvtTileBudgetRead<TQuery>(
            maxTileSize,
            build,
            async (q, limit, token) =>
            {
                var bytes = await execute(q, limit, token).ConfigureAwait(false);
                return bytes is null ? null : PooledTileData.FromOwnedArray(bytes);
            });
        return ReadBytesAsync(read, cancellationToken);
    }

    internal static async Task<byte[]?> ReadBytesAsync<TQuery>(
        MvtTileBudgetRead<TQuery> read,
        CancellationToken cancellationToken)
    {
        using var pooled = await ReadPooledAsync(read, cancellationToken).ConfigureAwait(false);
        return pooled is null ? null : pooled.Span.ToArray();
    }

    internal static async Task<PooledTileData?> ReadPooledAsync<TQuery>(
        MvtTileBudgetRead<TQuery> read,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read.Build);
        ArgumentNullException.ThrowIfNull(read.Execute);

        var density = read.ProbePointTile is null
            ? PointTileDensity.NotPointColumn
            : await read.ProbePointTile(cancellationToken).ConfigureAwait(false);
        Func<MvtTileBudgetStep, MvtTileBudgetStep?> advanceStep = density == PointTileDensity.NotPointColumn
            ? static current => current.Next()
            : static current => current.NextPointStep();
        var firstStep = density == PointTileDensity.Dense && !read.AtDeepestZoom ? MvtTileBudgetStep.DensePoint : MvtTileBudgetStep.Full;
        var step = firstStep;
        TileSizeLimitExceededException? refusal = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var tile = await read.Execute(read.Build(step), read.MaxTileSize, cancellationToken).ConfigureAwait(false);
                if (tile is { Length: > 0 } || step == firstStep)
                {
                    tile?.EncodingStrategy = step.Strategy;
                    return tile;
                }

                tile?.Dispose();
                step = advanceStep(step) ?? throw (refusal ?? new TileSizeLimitExceededException(-1, read.MaxTileSize));
            }
            catch (TileSizeLimitExceededException ex)
            {
                if (advanceStep(step) is not { } nextStep)
                {
                    throw;
                }

                refusal = ex;
                step = nextStep;
            }
        }
    }
}

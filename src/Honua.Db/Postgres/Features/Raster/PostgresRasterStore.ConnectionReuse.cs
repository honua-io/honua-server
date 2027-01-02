// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterStore
{
    private sealed record StretchBoundsLookup
    {
        public required RasterStretch Stretch { get; init; }
        public required int LayerId { get; init; }
        public required long RasterId { get; init; }
        public int[]? Bands { get; init; }
    }

    private sealed record SingleRasterStatsRead
    {
        public required int LayerId { get; init; }
        public required long RasterId { get; init; }
        public int[]? Bands { get; init; }
    }

    private sealed record MosaicStatsRead
    {
        public required int LayerId { get; init; }
        public required long[] RasterIds { get; init; }
        public required RasterMergeStrategy MergeStrategy { get; init; }
        public int[]? Bands { get; init; }
    }

    private sealed record SingleRasterHistogramRead
    {
        public required int LayerId { get; init; }
        public required long RasterId { get; init; }
        public int[]? Bands { get; init; }
        public required int BinCount { get; init; }
    }

    private sealed record MosaicHistogramRead
    {
        public required int LayerId { get; init; }
        public required long[] RasterIds { get; init; }
        public required RasterMergeStrategy MergeStrategy { get; init; }
        public int[]? Bands { get; init; }
        public required int BinCount { get; init; }
    }

    private async Task<IReadOnlyList<StretchBounds>?> ResolveStretchBoundsAsync(
        DbConnection connection,
        StretchBoundsLookup request,
        CancellationToken cancellationToken)
    {
        var stats = await GetStatisticsOnConnectionAsync(
            connection,
            new SingleRasterStatsRead { LayerId = request.LayerId, RasterId = request.RasterId, Bands = request.Bands },
            cancellationToken).ConfigureAwait(false);
        if (stats.Length == 0)
        {
            return null;
        }

        var histograms = await ResolveStretchHistogramsAsync(
            request.Stretch,
            () => GetHistogramsOnConnectionAsync(
                connection,
                new SingleRasterHistogramRead
                {
                    LayerId = request.LayerId,
                    RasterId = request.RasterId,
                    Bands = request.Bands,
                    BinCount = StretchHistogramBins
                },
                cancellationToken)).ConfigureAwait(false);
        return BuildStretchBounds(request.Stretch, stats, histograms);
    }

    private async Task<RasterStatistics[]> GetStatisticsOnConnectionAsync(
        DbConnection connection,
        SingleRasterStatsRead request,
        CancellationToken cancellationToken)
    {
        var stats = await ReadOrBackfillRasterStatisticsAsync(
            new SourceRangeRequest { Connection = connection, LayerId = request.LayerId, RasterIds = [request.RasterId] },
            cancellationToken).ConfigureAwait(false);

        if (request.Bands != null)
        {
            var ordered = OrderStatisticsByRequestedBands(stats, request.Bands);
            PostgresRasterLog.StatisticsCalculated(_logger, request.LayerId, request.RasterId, ordered.Length);
            return ordered;
        }

        PostgresRasterLog.StatisticsCalculated(_logger, request.LayerId, request.RasterId, stats.Count);
        return stats.ToArray();
    }

    private async Task<RasterStatistics[]> GetMosaicStatisticsOnConnectionAsync(
        DbConnection connection,
        MosaicStatsRead request,
        CancellationToken cancellationToken)
    {
        await _schemaGuard.VerifyRequirementAsync(
            connection,
            DatabaseSchemaRequirement.RasterLayerStatistics,
            cancellationToken).ConfigureAwait(false);

        var signature = CreateMosaicSignature(request.RasterIds);
        var strategyKey = request.MergeStrategy.ToString();

        var stats = await ReadPersistedLayerStatisticsAsync(
            connection, transaction: null, request.LayerId, strategyKey, signature, cancellationToken).ConfigureAwait(false);

        if (stats.Count == 0)
        {
            stats = await BackfillLayerStatisticsAsync(
                connection, request.LayerId, request.RasterIds, request.MergeStrategy, strategyKey, signature, cancellationToken)
                .ConfigureAwait(false);
        }

        return request.Bands != null ? OrderStatisticsByRequestedBands(stats, request.Bands) : stats.ToArray();
    }

    private static string BuildSinglePassBandVectorSql(string rastCte)
        => $"""
            WITH target AS MATERIALIZED (
                {rastCte}
            ),
            meta AS (
                SELECT COALESCE(ST_Width(t.rast), 0)::bigint * COALESCE(ST_Height(t.rast), 0)::bigint AS pixel_count,
                       ST_NumBands(t.rast) AS num_bands
                FROM target t
                WHERE t.rast IS NOT NULL
            ),
            band_list AS (
                SELECT DISTINCT b AS band
                FROM meta m,
                     LATERAL unnest(
                         CASE
                             WHEN @hasBands THEN @bands::int[]
                             ELSE ARRAY(SELECT generate_series(1, GREATEST(m.num_bands, 0)))
                         END
                     ) AS b
            )
            SELECT m.pixel_count, m.num_bands, p.band, p.cell_x, p.cell_y, p.val
            FROM meta m
            CROSS JOIN target t
            LEFT JOIN LATERAL (
                SELECT bl.band AS band, (pt).x AS cell_x, (pt).y AS cell_y, (pt).val AS val
                FROM band_list bl,
                     LATERAL ST_PixelAsPoints(t.rast, bl.band) AS pt
                WHERE m.pixel_count <= @maxPixels AND (pt).val IS NOT NULL
            ) AS p ON TRUE
            WHERE t.rast IS NOT NULL
            """;

    private static Dictionary<int, List<int>> BuildBandColumnMap(int[] bands)
    {
        var map = new Dictionary<int, List<int>>(bands.Length);
        for (var i = 0; i < bands.Length; i++)
        {
            if (!map.TryGetValue(bands[i], out var columns))
            {
                columns = new List<int>(1);
                map[bands[i]] = columns;
            }

            columns.Add(i);
        }

        return map;
    }

    private sealed class CellAccumulator
    {
        public CellAccumulator(double[] values) => Values = values;

        public double[] Values { get; }

        public int Filled { get; private set; }

        public void SetBandValue(List<int> columns, double value)
        {
            foreach (var column in columns)
            {
                Values[column] = value;
                Filled++;
            }
        }
    }
}

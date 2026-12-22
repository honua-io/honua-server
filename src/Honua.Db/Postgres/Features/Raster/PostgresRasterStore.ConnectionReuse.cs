// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterStore
{
    private readonly record struct StretchBoundsLookup(
        RasterStretch Stretch,
        int LayerId,
        long RasterId,
        int[]? Bands);

    private readonly record struct SingleRasterStatsRead(
        int LayerId,
        long RasterId,
        int[]? Bands);

    private readonly record struct MosaicStatsRead(
        int LayerId,
        long[] RasterIds,
        RasterMergeStrategy MergeStrategy,
        int[]? Bands);

    private readonly record struct SingleRasterHistogramRead(
        int LayerId,
        long RasterId,
        int[]? Bands,
        int BinCount);

    private readonly record struct MosaicHistogramRead(
        int LayerId,
        long[] RasterIds,
        RasterMergeStrategy MergeStrategy,
        int[]? Bands,
        int BinCount);

    private async Task<IReadOnlyList<StretchBounds>?> ResolveStretchBoundsAsync(
        DbConnection connection,
        StretchBoundsLookup request,
        CancellationToken cancellationToken)
    {
        var stats = await GetStatisticsOnConnectionAsync(
            connection,
            new SingleRasterStatsRead(request.LayerId, request.RasterId, request.Bands),
            cancellationToken).ConfigureAwait(false);
        if (stats.Length == 0)
        {
            return null;
        }

        var histograms = await ResolveStretchHistogramsAsync(
            request.Stretch,
            () => GetHistogramsOnConnectionAsync(
                connection,
                new SingleRasterHistogramRead(request.LayerId, request.RasterId, request.Bands, StretchHistogramBins),
                cancellationToken)).ConfigureAwait(false);
        return BuildStretchBounds(request.Stretch, stats, histograms);
    }

    private async Task<RasterStatistics[]> GetStatisticsOnConnectionAsync(
        DbConnection connection,
        SingleRasterStatsRead request,
        CancellationToken cancellationToken)
    {
        // Serve persisted statistics (written at import time, or backfilled below). Computing
        // ST_SummaryStats per request scans every raster pixel and takes tens of seconds on
        // real-world datasets, so the request path must never recompute.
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

        // Mosaic statistics are keyed by (layer, merge strategy, raster-id set) so any change
        // to the layer's raster membership invalidates the persisted rows automatically.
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

        if (request.Bands != null)
        {
            return OrderStatisticsByRequestedBands(stats, request.Bands);
        }

        return stats.ToArray();
    }

    private async Task<RasterHistogram[]> GetHistogramsOnConnectionAsync(
        DbConnection connection,
        SingleRasterHistogramRead request,
        CancellationToken cancellationToken)
    {
        var effectiveBands = await ResolveSingleRasterBandsAsync(connection, request, cancellationToken).ConfigureAwait(false);
        if (effectiveBands.Length == 0)
        {
            return Array.Empty<RasterHistogram>();
        }

        var batched = await TryGetHistogramsBatchedAsync(
            connection, request.LayerId, request.RasterId, effectiveBands, request.BinCount, cancellationToken).ConfigureAwait(false);
        if (batched is not null)
        {
            return batched;
        }

        var results = new List<RasterHistogram>(effectiveBands.Length);
        foreach (var band in effectiveBands)
        {
            var sql = $"""
                SELECT (h).min AS bin_min,
                       (h).max AS bin_max,
                       (h).count AS bin_count
                FROM (
                    SELECT ST_Histogram({_blocks.All("rd")}, @band, @binCount, false) AS h
                    FROM {_rasterDataTable} rd
                    WHERE rd.layer_id = @layerId AND rd.id = @rasterId
                ) sub
                """;
            results.Add(await ReadSingleBandHistogramAsync(
                connection,
                sql,
                band,
                request.BinCount,
                cmd =>
                {
                    AddParameter(cmd, "@layerId", request.LayerId);
                    AddParameter(cmd, "@rasterId", request.RasterId);
                },
                (request.LayerId, request.RasterId),
                cancellationToken).ConfigureAwait(false));
        }

        return results.ToArray();
    }

    private async Task<RasterHistogram[]> GetMosaicHistogramsOnConnectionAsync(
        DbConnection connection,
        MosaicHistogramRead request,
        CancellationToken cancellationToken)
    {
        var effectiveBands = await ResolveMosaicBandsAsync(connection, request, cancellationToken).ConfigureAwait(false);
        if (effectiveBands.Length == 0)
        {
            return Array.Empty<RasterHistogram>();
        }

        var results = new List<RasterHistogram>(effectiveBands.Length);
        foreach (var band in effectiveBands)
        {
            var sql = $"""
                WITH requested AS (
                    SELECT unnest(@rasterIds) AS raster_id
                ),
                source AS (
                    {AllPixelsMosaicSource}
                ),
                merged AS (
                    SELECT {CreateMosaicAggregateExpression(request.MergeStrategy)} AS rast
                    FROM source
                    WHERE rast IS NOT NULL
                )
                SELECT (h).min AS bin_min,
                       (h).max AS bin_max,
                       (h).count AS bin_count
                FROM (
                    SELECT ST_Histogram(rast, @band, @binCount, false) AS h
                    FROM merged
                    WHERE rast IS NOT NULL
                ) sub
                """;
            results.Add(await ReadSingleBandHistogramAsync(
                connection,
                sql,
                band,
                request.BinCount,
                cmd =>
                {
                    AddParameter(cmd, "@layerId", request.LayerId);
                    AddParameter(cmd, "@rasterIds", request.RasterIds);
                },
                (request.LayerId, request.RasterIds[0]),
                cancellationToken).ConfigureAwait(false));
        }

        return results.ToArray();
    }

    private async Task<int[]> ResolveSingleRasterBandsAsync(
        DbConnection connection,
        SingleRasterHistogramRead request,
        CancellationToken cancellationToken)
    {
        if (request.Bands is { Length: > 0 })
        {
            return request.Bands;
        }

        await using var bandsCommand = connection.CreateCommand();
        bandsCommand.CommandText = $"""
            SELECT band_count
            FROM {_rasterDataTable}
            WHERE layer_id = @layerId AND id = @rasterId
            """;
        AddParameter(bandsCommand, "@layerId", request.LayerId);
        AddParameter(bandsCommand, "@rasterId", request.RasterId);
        var bandCountResult = await bandsCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (bandCountResult is null or DBNull)
        {
            return Array.Empty<int>();
        }

        var totalBands = bandCountResult switch
        {
            int intValue => intValue,
            long longValue => checked((int)longValue),
            _ => Convert.ToInt32(bandCountResult, System.Globalization.CultureInfo.InvariantCulture)
        };
        var effectiveBands = new int[totalBands];
        for (var i = 0; i < totalBands; i++)
        {
            effectiveBands[i] = i + 1;
        }

        return effectiveBands;
    }

    private async Task<int[]> ResolveMosaicBandsAsync(
        DbConnection connection,
        MosaicHistogramRead request,
        CancellationToken cancellationToken)
    {
        if (request.Bands is { Length: > 0 })
        {
            return request.Bands;
        }

        await using var bandsCommand = connection.CreateCommand();
        bandsCommand.CommandText = $"""
            WITH requested AS (
                SELECT unnest(@rasterIds) AS raster_id
            ),
            source AS (
                {AllPixelsMosaicSource}
            ),
            merged AS (
                SELECT {CreateMosaicAggregateExpression(request.MergeStrategy)} AS rast
                FROM source
                WHERE rast IS NOT NULL
            )
            SELECT ST_NumBands(rast)
            FROM merged
            WHERE rast IS NOT NULL
            """;
        AddParameter(bandsCommand, "@layerId", request.LayerId);
        AddParameter(bandsCommand, "@rasterIds", request.RasterIds);
        var bandCountResult = await bandsCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (bandCountResult is null or DBNull)
        {
            return Array.Empty<int>();
        }

        var totalBands = Convert.ToInt32(bandCountResult, System.Globalization.CultureInfo.InvariantCulture);
        var effectiveBands = new int[totalBands];
        for (var i = 0; i < totalBands; i++)
        {
            effectiveBands[i] = i + 1;
        }

        return effectiveBands;
    }

    private async Task<RasterHistogram> ReadSingleBandHistogramAsync(
        DbConnection connection,
        string sql,
        int band,
        int binCount,
        Action<DbCommand> bindParameters,
        (int LayerId, long RasterId) logTarget,
        CancellationToken cancellationToken)
    {
        await using var histogramCommand = connection.CreateCommand();
        histogramCommand.CommandText = sql;
        bindParameters(histogramCommand);
        AddParameter(histogramCommand, "@band", band);
        AddParameter(histogramCommand, "@binCount", binCount);

        var counts = new long[binCount];
        double overallMin = double.NaN;
        double overallMax = double.NaN;
        var index = 0;

        try
        {
            await using var histogramReader = await histogramCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await histogramReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var binMin = histogramReader.IsDBNull(0) ? double.NaN : histogramReader.GetDouble(0);
                var binMax = histogramReader.IsDBNull(1) ? double.NaN : histogramReader.GetDouble(1);
                var count = histogramReader.IsDBNull(2) ? 0L :
                    histogramReader.GetValue(2) switch
                    {
                        long longValue => longValue,
                        int intValue => (long)intValue,
                        _ => Convert.ToInt64(histogramReader.GetValue(2), System.Globalization.CultureInfo.InvariantCulture)
                    };

                if (index < counts.Length)
                {
                    counts[index] = count;
                }

                if (index == 0)
                {
                    overallMin = binMin;
                }

                if (!double.IsNaN(binMax))
                {
                    overallMax = binMax;
                }

                index++;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // PostGIS ST_Histogram fails on uniform-value rasters; surface an empty
            // histogram so the endpoint stays well-shaped instead of 500ing.
            PostgresRasterLog.HistogramFailed(_logger, ex, logTarget.LayerId, logTarget.RasterId, band);
            return new RasterHistogram
            {
                Band = band,
                BinCount = 0,
                Min = 0,
                Max = 0,
                Counts = Array.Empty<long>()
            };
        }

        if (index < binCount)
        {
            Array.Resize(ref counts, index);
        }

        return new RasterHistogram
        {
            Band = band,
            BinCount = counts.Length,
            Min = double.IsNaN(overallMin) ? 0 : overallMin,
            Max = double.IsNaN(overallMax) ? 0 : overallMax,
            Counts = counts
        };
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
                SELECT b AS band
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
}

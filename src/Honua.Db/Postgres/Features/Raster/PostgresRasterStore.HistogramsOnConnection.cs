// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterStore
{
    private sealed record BandHistogramQuery
    {
        public required string Sql { get; init; }
        public required int Band { get; init; }
        public required int BinCount { get; init; }
        public required Action<DbCommand> BindParameters { get; init; }
    }

    private async Task<RasterHistogram[]> GetHistogramsOnConnectionAsync(
        DbConnection connection, SingleRasterHistogramRead request, CancellationToken cancellationToken)
    {
        var effectiveBands = await ResolveSingleRasterBandsAsync(connection, request, cancellationToken).ConfigureAwait(false);
        if (effectiveBands.Length == 0)
        {
            return Array.Empty<RasterHistogram>();
        }

        return await GetHistogramsBatchedAsync(
            connection, request.LayerId, request.RasterId, effectiveBands, request.BinCount, cancellationToken).ConfigureAwait(false);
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

        var sql = MosaicBandHistogramSql(request.MergeStrategy);
        var results = new List<RasterHistogram>(effectiveBands.Length);
        foreach (var band in effectiveBands)
        {
            results.Add(await ReadSingleBandHistogramAsync(
                connection,
                new BandHistogramQuery
                {
                    Sql = sql,
                    Band = band,
                    BinCount = request.BinCount,
                    BindParameters = cmd =>
                    {
                        AddParameter(cmd, "@layerId", request.LayerId);
                        AddParameter(cmd, "@rasterIds", request.RasterIds);
                    }
                },
                cancellationToken).ConfigureAwait(false));
        }

        return results.ToArray();
    }

    private string MosaicBandHistogramSql(RasterMergeStrategy mergeStrategy)
        => $"""
            WITH requested AS (SELECT unnest(@rasterIds) AS raster_id),
            source AS ({AllPixelsMosaicSource}),
            merged AS (SELECT {CreateMosaicAggregateExpression(mergeStrategy)} AS rast FROM source WHERE rast IS NOT NULL)
            SELECT (h).min AS bin_min, (h).max AS bin_max, (h).count AS bin_count
            FROM (SELECT ST_Histogram(rast, @band, @binCount, false) AS h FROM merged WHERE rast IS NOT NULL) sub
            """;

    private string SingleRasterBandCountSql()
        => $"SELECT band_count FROM {_rasterDataTable} WHERE layer_id = @layerId AND id = @rasterId";

    private string MosaicBandCountSql(RasterMergeStrategy mergeStrategy)
        => $"""
            WITH requested AS (SELECT unnest(@rasterIds) AS raster_id),
            source AS ({AllPixelsMosaicSource}),
            merged AS (SELECT {CreateMosaicAggregateExpression(mergeStrategy)} AS rast FROM source WHERE rast IS NOT NULL)
            SELECT ST_NumBands(rast) FROM merged WHERE rast IS NOT NULL
            """;

    private async Task<int[]> ResolveSingleRasterBandsAsync(
        DbConnection connection,
        SingleRasterHistogramRead request,
        CancellationToken cancellationToken)
    {
        if (request.Bands is { Length: > 0 })
        {
            return request.Bands;
        }

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = SingleRasterBandCountSql();
        AddParameter(cmd, "@layerId", request.LayerId);
        AddParameter(cmd, "@rasterId", request.RasterId);
        return ToBandNumbers(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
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

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = MosaicBandCountSql(request.MergeStrategy);
        AddParameter(cmd, "@layerId", request.LayerId);
        AddParameter(cmd, "@rasterIds", request.RasterIds);
        return ToBandNumbers(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private static int[] ToBandNumbers(object? bandCountResult)
    {
        if (bandCountResult is null or DBNull)
        {
            return Array.Empty<int>();
        }

        var totalBands = bandCountResult switch
        {
            int intValue => intValue,
            long longValue => checked((int)longValue),
            _ => Convert.ToInt32(bandCountResult, CultureInfo.InvariantCulture)
        };
        return Enumerable.Range(1, totalBands).ToArray();
    }

    private static async Task<RasterHistogram> ReadSingleBandHistogramAsync(
        DbConnection connection,
        BandHistogramQuery query,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = query.Sql;
        query.BindParameters(cmd);
        AddParameter(cmd, "@band", query.Band);
        AddParameter(cmd, "@binCount", query.BinCount);

        return await ReadHistogramBinsAsync(cmd, query, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<RasterHistogram> ReadHistogramBinsAsync(
        DbCommand cmd, BandHistogramQuery query, CancellationToken cancellationToken)
    {
        var counts = new long[query.BinCount];
        var (overallMin, overallMax, index) = (double.NaN, double.NaN, 0);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var (binMin, binMax, count) = ReadHistogramBin(reader);
            if (index < counts.Length) counts[index] = count;
            if (index == 0) overallMin = binMin;
            if (!double.IsNaN(binMax)) overallMax = binMax;
            index++;
        }

        if (index < query.BinCount) Array.Resize(ref counts, index);
        return new RasterHistogram
        {
            Band = query.Band,
            BinCount = counts.Length,
            Min = double.IsNaN(overallMin) ? 0 : overallMin,
            Max = double.IsNaN(overallMax) ? 0 : overallMax,
            Counts = counts
        };
    }

    private static (double BinMin, double BinMax, long Count) ReadHistogramBin(DbDataReader reader)
    {
        var binMin = reader.IsDBNull(0) ? double.NaN : reader.GetDouble(0);
        var binMax = reader.IsDBNull(1) ? double.NaN : reader.GetDouble(1);
        var count = reader.IsDBNull(2) ? 0L : reader.GetValue(2) switch
        {
            long longValue => longValue,
            int intValue => (long)intValue,
            _ => Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)
        };
        return (binMin, binMax, count);
    }
}

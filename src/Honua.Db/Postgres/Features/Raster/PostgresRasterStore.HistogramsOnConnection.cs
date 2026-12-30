// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.Raster.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterStore
{
    private sealed record BandHistogramQuery
    {
        public required string Sql { get; init; }
        public required int Band { get; init; }
        public required int BinCount { get; init; }
        public required Action<DbCommand> BindParameters { get; init; }
        public required (int LayerId, long RasterId) LogTarget { get; init; }
    }

    private async Task<RasterHistogram[]> GetHistogramsOnConnectionAsync(
        DbConnection connection, SingleRasterHistogramRead request, CancellationToken cancellationToken)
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

        var sql = SingleRasterBandHistogramSql();
        var results = new List<RasterHistogram>(effectiveBands.Length);
        foreach (var band in effectiveBands)
        {
            var query = new BandHistogramQuery
            {
                Sql = sql,
                Band = band,
                BinCount = request.BinCount,
                BindParameters = cmd => { AddParameter(cmd, "@layerId", request.LayerId); AddParameter(cmd, "@rasterId", request.RasterId); },
                LogTarget = (request.LayerId, request.RasterId)
            };
            results.Add(await ReadSingleBandHistogramAsync(connection, query, cancellationToken).ConfigureAwait(false));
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
                    },
                    LogTarget = (request.LayerId, request.RasterIds[0])
                },
                cancellationToken).ConfigureAwait(false));
        }

        return results.ToArray();
    }

    private string SingleRasterBandHistogramSql()
        => $"""
            SELECT (h).min AS bin_min, (h).max AS bin_max, (h).count AS bin_count
            FROM (
                SELECT ST_Histogram({_blocks.All("rd")}, @band, @binCount, false) AS h
                FROM {_rasterDataTable} rd
                WHERE rd.layer_id = @layerId AND rd.id = @rasterId
            ) sub
            """;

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

    private async Task<RasterHistogram> ReadSingleBandHistogramAsync(
        DbConnection connection,
        BandHistogramQuery query,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = query.Sql;
        query.BindParameters(cmd);
        AddParameter(cmd, "@band", query.Band);
        AddParameter(cmd, "@binCount", query.BinCount);

        try
        {
            return await ReadHistogramBinsAsync(cmd, query, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (!cancellationToken.IsCancellationRequested && IsUniformOrEmptyHistogramFailure(ex))
        {
            PostgresRasterLog.HistogramFailed(_logger, ex, query.LogTarget.LayerId, query.LogTarget.RasterId, query.Band);
            await EnsureConnectionOpenAsync(connection, cancellationToken).ConfigureAwait(false);
            return new RasterHistogram
            {
                Band = query.Band,
                BinCount = 0,
                Min = 0,
                Max = 0,
                Counts = Array.Empty<long>()
            };
        }
    }

    // Npgsql treats SQLSTATE class XX (InternalError, raised by PostGIS C functions such as
    // RASTER_histogram) as connection-breaking; reopen before reusing the connection for fallback
    // or subsequent band reads.
    private static async Task EnsureConnectionOpenAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static bool IsUniformOrEmptyHistogramFailure(PostgresException exception)
    {
        var message = exception.MessageText;
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        var isHistogramRoutine =
            string.Equals(exception.Routine, "RASTER_histogram", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exception.Routine, "rt_band_get_histogram", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("RASTER_histogram", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("rt_band_get_histogram", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("st_histogram", StringComparison.OrdinalIgnoreCase);

        if (exception.SqlState is PostgresErrorCodes.RaiseException or PostgresErrorCodes.InvalidParameterValue)
        {
            return isHistogramRoutine || message.Contains("histogram", StringComparison.OrdinalIgnoreCase);
        }

        return exception.SqlState == PostgresErrorCodes.InternalError &&
               isHistogramRoutine &&
               (message.Contains("Could not find raster band", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("no data", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("nodata", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("empty", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("uniform", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("width", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("histogram", StringComparison.OrdinalIgnoreCase));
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

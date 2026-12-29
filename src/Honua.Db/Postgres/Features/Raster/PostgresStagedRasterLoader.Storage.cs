// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresStagedRasterLoader
{
    private const string BestEffortSavepointName = "honua_staged_raster_best_effort";

    private async Task<StagedRasterPostgisLoadResult?> TryFindExistingByJobKeyAsync(
        JobKeyLookup lookup,
        CancellationToken cancellationToken)
    {
        await using var command = CreateSqlCommand(lookup.Connection, lookup.Transaction, $"""
            SELECT r.id, r.width, r.height, r.band_count, r.srid,
                   (SELECT COUNT(*)::integer FROM {RasterStatisticsTable} s WHERE s.raster_data_id = r.id) AS stats_count,
                   ARRAY(SELECT DISTINCT b.overview_factor FROM {RasterBlocksTable} b
                         WHERE b.raster_data_id = r.id AND b.overview_factor > 1
                         ORDER BY b.overview_factor) AS overview_factors
            FROM {RasterDataTable} r
            WHERE r.layer_id = @layerId AND r.source_job_key = @sourceJobKey
            LIMIT 1
            """);
        command.AddParameter("@layerId", lookup.Request.LayerId);
        command.AddParameter("@sourceJobKey", lookup.Request.SourceJobKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;

        var srid = reader.IsDBNull(4) ? 0 : reader.GetInt32(4);
        return new StagedRasterPostgisLoadResult
        {
            RasterId = reader.GetInt64(0),
            LayerId = lookup.Request.LayerId,
            Width = reader.GetInt32(1),
            Height = reader.GetInt32(2),
            BandCount = reader.GetInt32(3),
            Srid = srid == 0 ? null : srid,
            StatisticsBands = reader.GetInt32(5),
            OverviewFactorsBuilt = reader.IsDBNull(6) ? [] : reader.GetFieldValue<int[]>(6),
            TilesGenerated = 0,
            AlreadyExisted = true,
        };
    }

    private async Task EnforceLayerHomogeneityAsync(
        AtomicLoadContext load,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = CreateSqlCommand(load.Connection, transaction, $"""
            SELECT COUNT(*), MIN(srid), MAX(srid), MIN(band_count), MAX(band_count)
            FROM {RasterDataTable}
            WHERE layer_id = @layerId
            """);
        command.AddParameter("@layerId", load.Request.LayerId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.GetInt64(0) == 0)
        {
            return;
        }

        var minSrid = reader.GetInt32(1);
        var maxSrid = reader.GetInt32(2);
        var minBands = reader.GetInt32(3);
        var maxBands = reader.GetInt32(4);
        if (minSrid != maxSrid || minBands != maxBands || minSrid != load.Grid.Srid || minBands != load.Metadata.BandCount)
        {
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.InvalidRequest,
                $"Layer {load.Request.LayerId} requires homogeneous SRID ({minSrid}) and band count ({minBands}); staged raster has SRID={load.Grid.Srid}, BandCount={load.Metadata.BandCount}.");
        }
    }

    private async Task<long> InsertRasterHeaderAsync(
        AtomicLoadContext load,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = CreateSqlCommand(load.Connection, transaction, $"""
            INSERT INTO {RasterDataTable} (
                layer_id, name, description, acquisition_date,
                second_band_is_alpha, fourth_band_is_alpha,
                width, height, band_count, pixel_type, srid,
                upper_left_x, upper_left_y, scale_x, scale_y, skew_x, skew_y,
                band_nodata, convex_hull, envelope, source_job_key)
            VALUES (
                @layerId, @name, @description, @acquisitionDate,
                @secondAlpha, @fourthAlpha,
                @width, @height, @bandCount, @pixelType, @srid,
                @ulX, @ulY, @scaleX, @scaleY, 0, 0,
                @bandNoData,
                ST_SetSRID(ST_MakeEnvelope(@minX, @minY, @maxX, @maxY, @srid), @srid),
                ST_SetSRID(ST_MakeEnvelope(@minX, @minY, @maxX, @maxY, @srid), @srid),
                @sourceJobKey)
            RETURNING id
            """);
        BindHeaderParameters(command, load);
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private static void BindHeaderParameters(DbCommand command, AtomicLoadContext load)
    {
        var ext = load.Metadata.Extent;
        command.AddParameter("@layerId", load.Request.LayerId);
        command.AddParameter("@name", load.Request.Name);
        command.AddParameter("@description", (object?)load.Request.Description ?? DBNull.Value);
        command.AddParameter("@acquisitionDate", load.Request.AcquisitionDate.HasValue ? (object)load.Request.AcquisitionDate.Value : DBNull.Value);
        command.AddParameter("@secondAlpha", load.Request.SecondBandIsAlpha);
        command.AddParameter("@fourthAlpha", load.Request.FourthBandIsAlpha);
        command.AddParameter("@width", load.Metadata.Width);
        command.AddParameter("@height", load.Metadata.Height);
        command.AddParameter("@bandCount", load.Metadata.BandCount);
        command.AddParameter("@pixelType", load.Grid.PixelType);
        command.AddParameter("@srid", load.Grid.Srid);
        command.AddParameter("@ulX", load.Grid.UpperLeftX);
        command.AddParameter("@ulY", load.Grid.UpperLeftY);
        command.AddParameter("@scaleX", load.Grid.ScaleX);
        command.AddParameter("@scaleY", load.Grid.ScaleY);
        command.AddParameter("@bandNoData", load.Grid.BandNoData);
        command.AddParameter("@minX", ext.XMin);
        command.AddParameter("@minY", ext.YMin);
        command.AddParameter("@maxX", ext.XMax);
        command.AddParameter("@maxY", ext.YMax);
        command.AddParameter("@sourceJobKey", load.Request.SourceJobKey);
    }

    private async Task<int> ComputeAndStoreStatisticsAsync(
        RasterWriteTarget target,
        CancellationToken cancellationToken)
    {
        await using var command = CreateSqlCommand(target.Load.Connection, target.Transaction, $"""
            WITH per_band AS MATERIALIZED (
                SELECT g.band_num, {Blocks.NativeBandStatistics("r", "g.band_num")} AS stats,
                       r.width::bigint * r.height::bigint AS total_pixels
                FROM {RasterDataTable} r
                CROSS JOIN generate_series(1, @bandCount) AS g(band_num)
                WHERE r.id = @rasterId
            )
            INSERT INTO {RasterStatisticsTable} (
                raster_data_id, band_number, min_value, max_value, mean_value, std_dev, valid_pixel_count, nodata_pixel_count)
            SELECT @rasterId, band_num,
                   (stats).min, (stats).max, (stats).mean, (stats).stddev,
                   (stats).count, total_pixels - (stats).count
            FROM per_band
            """);
        command.AddParameter("@rasterId", target.RasterId);
        command.AddParameter("@bandCount", target.Load.Metadata.BandCount);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<int[]> BuildPostgisOverviewsAndFootprintAsync(
        PostLoadContext context,
        CancellationToken cancellationToken)
    {
        var built = new List<int>(context.BlockFactors.Where(static f => f > 1));
        if (context.Load.Grid.Srid > 0)
        {
            await StoreRasterOverviewsAsync(context, cancellationToken).ConfigureAwait(false);
            await StoreRasterFootprintAsync(context, cancellationToken).ConfigureAwait(false);
        }

        return built.Distinct().Order().ToArray();
    }

    private async Task StoreRasterOverviewsAsync(PostLoadContext context, CancellationToken cancellationToken)
    {
        var factors = context.Load.Request.OverviewFactors.Where(static f => f >= 2).Distinct().Order().ToArray();
        foreach (var factor in factors)
        {
            var sourceBlockFactor = context.BlockFactors.Where(f => f <= factor).DefaultIfEmpty(1).Max();
            await RunBestEffortSavepointAsync(
                context,
                new BestEffortOperation(
                    () => InsertRasterOverviewFactorAsync(context, (factor, sourceBlockFactor), cancellationToken),
                    ex => $"Overview pyramid build skipped for factor {factor}: {ex.SqlState}."),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task InsertRasterOverviewFactorAsync(
        PostLoadContext context,
        (int Factor, int SourceBlockFactor) factors,
        CancellationToken cancellationToken)
    {
        var blockSource = $"(SELECT ST_Union(b.rast) FROM {RasterBlocksTable} b WHERE b.raster_data_id = r.id AND b.overview_factor = @sourceFactor)";
        var mercatorRaster = RasterWebMercatorSql.BuildRasterExpression(blockSource, context.Load.Grid.Srid);
        await using var command = CreateSqlCommand(context.Load.Connection, context.Transaction, $"""
            WITH src AS (SELECT {mercatorRaster} AS rast FROM {RasterDataTable} r WHERE r.id = @rasterId),
            scaled AS (SELECT GREATEST(abs(ST_ScaleX(rast)) * (@factor::double precision / @sourceFactor::double precision), abs(ST_ScaleX(rast))) AS target_res, rast FROM src)
            INSERT INTO {RasterOverviewsTable} (raster_data_id, overview_factor, raster, ground_resolution)
            SELECT @rasterId, @factor, ST_Rescale(rast, target_res, -target_res, 'NearestNeighbor'), target_res
            FROM scaled WHERE target_res > abs(ST_ScaleX(rast))
            ON CONFLICT (raster_data_id, overview_factor) DO UPDATE SET
                raster = EXCLUDED.raster, ground_resolution = EXCLUDED.ground_resolution, created_at = NOW()
            """);
        command.CommandTimeout = OverviewComputeTimeoutSeconds;
        command.AddParameter("@rasterId", context.RasterId);
        command.AddParameter("@factor", factors.Factor);
        command.AddParameter("@sourceFactor", factors.SourceBlockFactor);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task StoreRasterFootprintAsync(PostLoadContext context, CancellationToken cancellationToken)
    {
        await RunBestEffortSavepointAsync(
            context,
            new BestEffortOperation(
                () => InsertRasterFootprintAsync(context, cancellationToken),
                ex => $"Footprint/seamline store skipped: {ex.SqlState}."),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task InsertRasterFootprintAsync(PostLoadContext context, CancellationToken cancellationToken)
    {
        await using var command = CreateSqlCommand(context.Load.Connection, context.Transaction, $"""
            INSERT INTO {RasterFootprintsTable} (raster_data_id, footprint, seamline, srid, updated_at)
            SELECT @rasterId, convex_hull, convex_hull, @srid, NOW()
            FROM {RasterDataTable}
            WHERE id = @rasterId AND convex_hull IS NOT NULL
            ON CONFLICT (raster_data_id) DO UPDATE SET
                footprint = EXCLUDED.footprint, seamline = EXCLUDED.seamline, srid = EXCLUDED.srid, updated_at = NOW()
            """);
        command.AddParameter("@rasterId", context.RasterId);
        command.AddParameter("@srid", context.Load.Grid.Srid);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task RunBestEffortSavepointAsync(
        PostLoadContext context,
        BestEffortOperation operation,
        CancellationToken cancellationToken)
    {
        await ExecuteSqlAsync(context, $"SAVEPOINT {BestEffortSavepointName}", cancellationToken).ConfigureAwait(false);
        try
        {
            await operation.Work().ConfigureAwait(false);
            await ExecuteSqlAsync(context, $"RELEASE SAVEPOINT {BestEffortSavepointName}", cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex)
        {
            await ExecuteSqlAsync(context, $"ROLLBACK TO SAVEPOINT {BestEffortSavepointName}", cancellationToken).ConfigureAwait(false);
            await ExecuteSqlAsync(context, $"RELEASE SAVEPOINT {BestEffortSavepointName}", cancellationToken).ConfigureAwait(false);
            context.Warnings.Add(operation.WarningFactory(ex));
        }
    }

    private static async Task ExecuteSqlAsync(
        PostLoadContext context,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = CreateSqlCommand(context.Load.Connection, context.Transaction, sql);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed record BestEffortOperation(Func<Task> Work, Func<PostgresException, string> WarningFactory);
}

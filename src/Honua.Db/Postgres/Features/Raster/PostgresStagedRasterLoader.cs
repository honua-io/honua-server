// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresStagedRasterLoader : IStagedRasterPostgisLoader
{
    private const int RasterImportLayerLockNamespace = 0x0484_5221;
    private const int OverviewComputeTimeoutSeconds = 300;
    private const long MaxStagedDecodedBytes = 4L * 1024 * 1024 * 1024;
    private const int MaxSingleTileDecodedBytes = 32 * 1024 * 1024;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly IDatabaseSchemaGuard _schemaGuard;
    private readonly ILogger<PostgresStagedRasterLoader> _logger;
    private string? _configuredSchema;

    public PostgresStagedRasterLoader(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        IDatabaseSchemaGuard schemaGuard,
        ILogger<PostgresStagedRasterLoader> logger)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _schemaGuard = schemaGuard ?? throw new ArgumentNullException(nameof(schemaGuard));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public IReadOnlyList<ICloudRangeReader> CloudRangeReaders { get; init; } = [];

    public string? SchemaName
    {
        init
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                _configuredSchema = value;
            }
        }
    }

    private string RasterDataTable => SchemaSearchPath.QualifyTable("raster_data", _configuredSchema);
    private string RasterBlocksTable => SchemaSearchPath.QualifyTable("raster_blocks", _configuredSchema);
    private string RasterStatisticsTable => SchemaSearchPath.QualifyTable("raster_statistics", _configuredSchema);
    private string RasterOverviewsTable => SchemaSearchPath.QualifyTable("raster_overviews", _configuredSchema);
    private string RasterFootprintsTable => SchemaSearchPath.QualifyTable("raster_footprints", _configuredSchema);
    private RasterBlockSql Blocks => new(_configuredSchema);

    public async Task<StagedRasterPostgisLoadResult> LoadFromStagedObjectAsync(
        StagedRasterPostgisLoadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);

        await using var rangeSource = await OpenRangeSourceAsync(request, cancellationToken).ConfigureAwait(false);
        var metadata = await new CogMetadataExtractor()
            .ReadMetadataAsync(rangeSource.Reader, rangeSource.Bucket, rangeSource.Key, cancellationToken)
            .ConfigureAwait(false);
        var validated = ValidateCogMetadata(metadata, request);

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await EnsureRasterStorageAsync(connection, cancellationToken).ConfigureAwait(false);

        var load = new AtomicLoadContext
        {
            Connection = connection,
            Request = request,
            RangeSource = rangeSource,
            Metadata = metadata,
            Grid = validated,
        };
        return await ExecuteWithUniqueConvergenceAsync(load, cancellationToken).ConfigureAwait(false);
    }

    private async Task<StagedRasterPostgisLoadResult> ExecuteWithUniqueConvergenceAsync(
        AtomicLoadContext load,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ExecuteAtomicLoadAsync(load, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            var existing = await TryFindExistingByJobKeyAsync(
                new JobKeyLookup(load.Connection, null, load.Request), cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }
    }

    private async Task<StagedRasterPostgisLoadResult> ExecuteAtomicLoadAsync(
        AtomicLoadContext load,
        CancellationToken cancellationToken)
    {
        await using var transaction = await load.Connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var result = await RunAtomicLoadBodyAsync(load, transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            if (!result.AlreadyExisted)
            {
                PostgresRasterImportLog.ImportCompleted(_logger, result.RasterId, load.Request.LayerId, 0d);
            }

            return result;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            await TryRollbackAsync(transaction).ConfigureAwait(false);
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.NotFound,
                $"Layer {load.Request.LayerId} does not exist.",
                ex);
        }
        catch
        {
            await TryRollbackAsync(transaction).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<StagedRasterPostgisLoadResult> RunAtomicLoadBodyAsync(
        AtomicLoadContext load,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        await AcquireLayerImportLockAsync(load, transaction, cancellationToken).ConfigureAwait(false);
        var existing = await TryFindExistingByJobKeyAsync(
            new JobKeyLookup(load.Connection, transaction, load.Request), cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        await EnforceLayerHomogeneityAsync(load, transaction, cancellationToken).ConfigureAwait(false);
        var rasterId = await InsertRasterHeaderAsync(load, transaction, cancellationToken).ConfigureAwait(false);
        var target = new RasterWriteTarget(load, transaction, rasterId);
        var blockFactors = await StreamAllTilesAsync(target, cancellationToken).ConfigureAwait(false);
        var statsBands = await ComputeAndStoreStatisticsAsync(target, cancellationToken).ConfigureAwait(false);
        var warnings = new List<string>();
        var postLoad = new PostLoadContext { Load = load, Transaction = transaction, RasterId = rasterId, BlockFactors = blockFactors, Warnings = warnings };
        var overviewFactors = await BuildPostgisOverviewsAndFootprintAsync(postLoad, cancellationToken).ConfigureAwait(false);

        return new StagedRasterPostgisLoadResult
        {
            RasterId = rasterId,
            LayerId = load.Request.LayerId,
            Width = load.Metadata.Width,
            Height = load.Metadata.Height,
            BandCount = load.Metadata.BandCount,
            Srid = load.Grid.Srid == 0 ? null : load.Grid.Srid,
            StatisticsBands = statsBands,
            OverviewFactorsBuilt = overviewFactors,
            TilesGenerated = 0,
            AlreadyExisted = false,
            Warnings = warnings,
        };
    }

    private async Task EnsureRasterStorageAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (!await PostgresRasterStorageProbe.IsInstalledAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            throw new RasterStorageUnavailableException();
        }

        await _schemaGuard.VerifyRequirementAsync(
            connection,
            DatabaseSchemaRequirement.RasterExternalStorage,
            cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateRequest(StagedRasterPostgisLoadRequest request)
    {
        if (request.LayerId <= 0)
        {
            throw new StagedRasterImportException(StagedRasterImportErrorKind.InvalidRequest, "LayerId must be positive.");
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new StagedRasterImportException(StagedRasterImportErrorKind.InvalidRequest, "Raster name is required.");
        }

        if (string.IsNullOrWhiteSpace(request.SourceJobKey))
        {
            throw new StagedRasterImportException(StagedRasterImportErrorKind.InvalidRequest, "SourceJobKey is required.");
        }
    }

    private static ValidatedGrid ValidateCogMetadata(CogMetadata metadata, StagedRasterPostgisLoadRequest request)
    {
        if (metadata.Width <= 0 || metadata.Height <= 0 || metadata.BandCount <= 0 || metadata.OverviewLevels.Length == 0)
        {
            throw new StagedRasterImportException(StagedRasterImportErrorKind.InvalidRequest, "Staged raster has invalid dimensions or empty IFD.");
        }

        if (metadata.TileWidth <= 0 || metadata.TileHeight <= 0)
        {
            throw new StagedRasterImportException(StagedRasterImportErrorKind.InvalidRequest, "Staged raster must be tiled before PostGIS loading.");
        }

        var bytesPerSample = Math.Max(1, metadata.BitsPerSample / 8);
        long decodedBytes;
        try
        {
            decodedBytes = checked((long)metadata.Width * metadata.Height * metadata.BandCount * bytesPerSample);
        }
        catch (OverflowException ex)
        {
            throw new StagedRasterImportException(StagedRasterImportErrorKind.TooLarge, "Staged raster decoded size overflows bounds.", ex);
        }

        if (decodedBytes > MaxStagedDecodedBytes)
        {
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.TooLarge,
                $"Staged raster decoded footprint ({decodedBytes} bytes) exceeds the {MaxStagedDecodedBytes}-byte staging limit.");
        }

        return BuildValidatedGrid(metadata, request);
    }

    private static ValidatedGrid BuildValidatedGrid(CogMetadata metadata, StagedRasterPostgisLoadRequest request)
    {
        var ext = metadata.Extent;
        if (!double.IsFinite(ext.XMin) || !double.IsFinite(ext.YMin)
            || !double.IsFinite(ext.XMax) || !double.IsFinite(ext.YMax)
            || ext.XMax <= ext.XMin || ext.YMax <= ext.YMin)
        {
            throw new StagedRasterImportException(StagedRasterImportErrorKind.InvalidRequest, "Staged raster has invalid or non-finite spatial bounds.");
        }

        var srid = request.ExplicitSrid ?? metadata.Srid;
        return new ValidatedGrid
        {
            Srid = srid,
            PixelType = PostgisRasterWkbEncoder.ToPostgisPixelType(metadata.PixelType, metadata.BitsPerSample),
            ScaleX = (ext.XMax - ext.XMin) / metadata.Width,
            ScaleY = -((ext.YMax - ext.YMin) / metadata.Height),
            UpperLeftX = ext.XMin,
            UpperLeftY = ext.YMax,
            BandNoData = ResolveBandNoData(metadata, request.ExplicitNoData),
        };
    }

    private static double?[] ResolveBandNoData(CogMetadata metadata, double? explicitNoData)
    {
        double? parsed = explicitNoData;
        if (!parsed.HasValue && !string.IsNullOrWhiteSpace(metadata.NoData)
            && double.TryParse(metadata.NoData.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var fromTag)
            && double.IsFinite(fromTag))
        {
            parsed = fromTag;
        }

        var result = new double?[metadata.BandCount];
        Array.Fill(result, parsed);
        return result;
    }

    private static async Task AcquireLayerImportLockAsync(
        AtomicLoadContext load,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = load.Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT pg_advisory_xact_lock(@namespace, @layerId);";
        command.AddParameter("@namespace", RasterImportLayerLockNamespace);
        command.AddParameter("@layerId", load.Request.LayerId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static DbCommand CreateSqlCommand(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static async Task TryRollbackAsync(DbTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // Provider already disposed or aborted the transaction; preserve original exception.
        }
    }

    private sealed record JobKeyLookup(DbConnection Connection, DbTransaction? Transaction, StagedRasterPostgisLoadRequest Request);

    private sealed record RasterWriteTarget(AtomicLoadContext Load, DbTransaction Transaction, long RasterId);

    private sealed class ValidatedGrid
    {
        public required int Srid { get; init; }
        public required string PixelType { get; init; }
        public required double ScaleX { get; init; }
        public required double ScaleY { get; init; }
        public required double UpperLeftX { get; init; }
        public required double UpperLeftY { get; init; }
        public required double?[] BandNoData { get; init; }
    }

    private sealed class AtomicLoadContext
    {
        public required DbConnection Connection { get; init; }
        public required StagedRasterPostgisLoadRequest Request { get; init; }
        public required StagedRangeSource RangeSource { get; init; }
        public required CogMetadata Metadata { get; init; }
        public required ValidatedGrid Grid { get; init; }
    }

    private sealed class PostLoadContext
    {
        public required AtomicLoadContext Load { get; init; }
        public required DbTransaction Transaction { get; init; }
        public required long RasterId { get; init; }
        public required IReadOnlyList<int> BlockFactors { get; init; }
        public required List<string> Warnings { get; init; }
    }
}

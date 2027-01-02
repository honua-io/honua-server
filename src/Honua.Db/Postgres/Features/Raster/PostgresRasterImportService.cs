// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed class PostgresRasterImportService : IRasterImportService
{
    // GeoTIFF magic bytes: "II" (little-endian) or "MM" (big-endian) followed by 42
    private static readonly byte[] _tiffLittleEndian = [0x49, 0x49, 0x2A, 0x00];
    private static readonly byte[] _tiffBigEndian = [0x4D, 0x4D, 0x00, 0x2A];
    // BigTIFF variants
    private static readonly byte[] _bigTiffLittleEndian = [0x49, 0x49, 0x2B, 0x00];
    private static readonly byte[] _bigTiffBigEndian = [0x4D, 0x4D, 0x00, 0x2B];
    // PNG signature: 8-byte header
    internal static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    // JPEG SOI marker: 0xFF 0xD8
    private static readonly byte[] _jpegSoiMarker = [0xFF, 0xD8];
    // Stable namespace for PostgreSQL two-key advisory locks used by raster imports.
    private const int RasterImportLayerLockNamespace = 0x0484_5221;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ICrsDetectionService _crsDetectionService;
    private readonly ILogger<PostgresRasterImportService> _logger;
    private readonly IDatabaseSchemaGuard _schemaGuard;
    private readonly string _rasterDataTable;
    private readonly string _rasterStatisticsTable;
    private readonly string _rasterTilesTable;
    private readonly string _rasterOverviewsTable;
    private readonly string _rasterFootprintsTable;
    private readonly RasterBlockSql _blocks;

    public PostgresRasterImportService(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ICrsDetectionService crsDetectionService,
        ILogger<PostgresRasterImportService> logger,
        IDatabaseSchemaGuard schemaGuard,
        string? schemaName = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _crsDetectionService = crsDetectionService ?? throw new ArgumentNullException(nameof(crsDetectionService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _schemaGuard = schemaGuard ?? throw new ArgumentNullException(nameof(schemaGuard));

        _rasterDataTable = SchemaSearchPath.QualifyTable("raster_data", schemaName);
        _rasterStatisticsTable = SchemaSearchPath.QualifyTable("raster_statistics", schemaName);
        _rasterTilesTable = SchemaSearchPath.QualifyTable("raster_tiles", schemaName);
        _rasterOverviewsTable = SchemaSearchPath.QualifyTable("raster_overviews", schemaName);
        _rasterFootprintsTable = SchemaSearchPath.QualifyTable("raster_footprints", schemaName);
        _blocks = new RasterBlockSql(schemaName);
    }

    public SupportedRasterFormat? DetectFormat(string fileName) =>
        RasterImportFormatDetector.DetectFormat(fileName);

    public string[] GetSupportedExtensions() => [.. RasterImportFormatDetector.SupportedExtensions];

    public async Task<RasterImportResult> ImportAsync(
        RasterImportRequest request,
        IProgress<RasterImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var operationId = Guid.NewGuid().ToString();
        var startedAt = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var warnings = new List<string>();

        ReportProgress(progress, operationId, startedAt, RasterImportPhase.Validating, OperationStatus.Processing, "Validating raster file");
        PostgresRasterImportLog.ImportStarted(_logger, request.LayerId, request.FileName, request.Format);

        try
        {
            // Phase 1: Validate the file
            ValidateRequest(request);
            var fileBytes = await ReadFileBytesAsync(request.FilePath, cancellationToken).ConfigureAwait(false);
            ValidateFileContent(fileBytes, request);

            // Phase 2: Ingest into raster_data
            ReportProgress(progress, operationId, startedAt, RasterImportPhase.Ingesting, OperationStatus.Processing, "Loading raster into PostGIS");

            await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await EnsureRasterStorageAsync(connection, request, cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

            long rasterId;
            try
            {
                await AcquireLayerImportLockAsync(
                    connection, transaction, request.LayerId, cancellationToken).ConfigureAwait(false);

                var ingest = await PrepareIngestAsync(request, warnings, cancellationToken).ConfigureAwait(false);
                rasterId = await InsertRasterDataAsync(
                    connection, transaction, request, ingest with { FileBytes = fileBytes }, cancellationToken).ConfigureAwait(false);

                var (width, height, bandCount, srid) = await ReadRasterMetadataAsync(
                    connection, transaction, rasterId, cancellationToken).ConfigureAwait(false);

                // Validate SRID was resolved
                if (srid == 0 && request.Srid == null)
                {
                    warnings.Add("No CRS detected from file. SRID defaults to 0 (unknown). Specify 'srid' to set explicitly.");
                }

                PostgresRasterImportLog.RasterIngested(_logger, rasterId, width, height, bandCount, srid);

                // Per-layer SRID and band-count homogeneity guard. ST_Union (used by mosaic
                // export/identify/tile/statistics paths) requires all rasters in a layer to share
                // the same SRID and band count; otherwise PostGIS aborts with an opaque error at
                // query time. Reject the upload before commit so callers see a structured 400.
                // Inner catch block handles the rollback; do not roll back here.
                var homogeneityError = await CheckLayerHomogeneityAsync(
                    connection, transaction, request.LayerId, rasterId, srid, bandCount, cancellationToken).ConfigureAwait(false);
                if (homogeneityError != null)
                {
                    throw new RasterImportRequestException(homogeneityError);
                }

                // Phase 3: Compute band statistics
                ReportProgress(progress, operationId, startedAt, RasterImportPhase.ComputingStatistics, OperationStatus.Processing,
                    "Computing band statistics", rasterId: rasterId, totalBands: bandCount);

                var statsBands = await ComputeAndStoreStatisticsAsync(
                    connection, transaction, rasterId, bandCount, progress, operationId, startedAt, cancellationToken).ConfigureAwait(false);

                PostgresRasterImportLog.StatisticsComputed(_logger, rasterId, statsBands);

                // Phase 4: Pre-generate tiles (requires a known CRS for reprojection to Web Mercator)
                var tilesGenerated = 0;
                if (request.TileZoomLevels.Length > 0 && srid > 0)
                {
                    ReportProgress(progress, operationId, startedAt, RasterImportPhase.GeneratingTiles, OperationStatus.Processing,
                        "Pre-generating tiles", rasterId: rasterId);
                    await EnsureGdalDriversEnabledAsync(connection, [PostgresRasterGdalDriverProbe.Png], cancellationToken)
                        .ConfigureAwait(false);

                    tilesGenerated = await GenerateAndStoreTilesAsync(
                        connection, transaction, rasterId, srid, request.TileZoomLevels,
                        progress, operationId, startedAt, cancellationToken).ConfigureAwait(false);

                    PostgresRasterImportLog.TilesPreGenerated(_logger, rasterId, tilesGenerated, request.TileZoomLevels.Length);
                }
                else if (request.TileZoomLevels.Length > 0 && srid <= 0)
                {
                    warnings.Add("Tile pre-generation skipped: raster has no known CRS (SRID 0). Set 'srid' explicitly to enable tiling.");
                }

                // Phase 5: Optional persisted overview pyramids. Dynamic tile reads sample the
                // original raster because these rows have no native-source lineage, so
                // the default request leaves OverviewFactors empty. Best-effort when a
                // caller still sets factors: a missing raster_overviews table (schema predates
                // migration 061) is tolerated.
                if (request.OverviewFactors.Length > 0 && srid > 0)
                {
                    await GenerateAndStoreOverviewsAsync(
                        connection, transaction, rasterId, srid, request.OverviewFactors, warnings, cancellationToken).ConfigureAwait(false);
                }
                else if (request.OverviewFactors.Length > 0 && srid <= 0)
                {
                    warnings.Add("Overview pyramid build skipped: raster has no known CRS (SRID 0). Set 'srid' explicitly to enable overviews.");
                }

                // Phase 6: Persist the per-raster footprint (and a default seamline equal to the
                // footprint) so esriMosaicSeamline can clip each raster to its cutline before the
                // union. Best-effort: a missing raster_footprints table (schema predates
                // migration 062) is tolerated; seamline mosaics then fall back to the footprint.
                if (srid > 0)
                {
                    await GenerateAndStoreFootprintAsync(
                        connection, transaction, rasterId, srid, warnings, cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);

                stopwatch.Stop();
                var completedAt = DateTimeOffset.UtcNow;
                ReportProgress(progress, operationId, startedAt, RasterImportPhase.Completed, OperationStatus.Completed,
                    "Import completed", rasterId: rasterId, percentComplete: 100, completedAt: completedAt,
                    warnings: warnings);

                PostgresRasterImportLog.ImportCompleted(_logger, rasterId, request.LayerId, stopwatch.Elapsed.TotalSeconds);

                return RasterImportResult.CreateSuccess(
                    rasterId, request.LayerId, request.Name, request.Format,
                    srid == 0 ? null : srid, width, height, bandCount,
                    statsBands, tilesGenerated, stopwatch.Elapsed, warnings);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
            {
                await TryRollbackAsync(transaction).ConfigureAwait(false);
                throw new RasterImportRequestException(
                    new RasterImportRefusal($"Layer {request.LayerId} does not exist.", RasterImportFailureKind.LayerNotFound), ex);
            }
            catch (PostgresException ex) when (IsRasterDataError(ex))
            {
                await TryRollbackAsync(transaction).ConfigureAwait(false);
                throw new RasterImportRequestException(
                    new RasterImportRefusal(
                        $"PostGIS could not process raster file '{request.FileName}'; it may be damaged or use a layout PostGIS does not support.",
                        RasterImportFailureKind.InvalidRequest),
                    ex);
            }
            catch
            {
                await TryRollbackAsync(transaction).ConfigureAwait(false);
                throw;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ReportProgress(progress, operationId, startedAt, RasterImportPhase.Failed, OperationStatus.Cancelled,
                "Import cancelled", completedAt: DateTimeOffset.UtcNow);
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException
            or NotSupportedException or FileNotFoundException)
        {
            // Validation / user-input errors â€” return a failure result so the endpoint can map to 400.
            stopwatch.Stop();
            PostgresRasterImportLog.ImportFailed(_logger, ex, request.LayerId, request.FileName);
            var refusal = ex is RasterImportRequestException refused
                ? refused.Refusal
                : new RasterImportRefusal("Import failed.", RasterImportFailureKind.InvalidRequest);

            ReportProgress(progress, operationId, startedAt, RasterImportPhase.Failed, OperationStatus.Failed,
                refusal.Detail, completedAt: DateTimeOffset.UtcNow,
                errorMessage: refusal.Detail, warnings: warnings);

            return RasterImportResult.CreateFailure(request, refusal, stopwatch.Elapsed, warnings);
        }
        catch (Exception ex)
        {
            // Infrastructure / unexpected errors â€” log, update progress, and rethrow so the
            // endpoint returns 500 with a generic message (no internal details leaked).
            stopwatch.Stop();
            PostgresRasterImportLog.ImportFailed(_logger, ex, request.LayerId, request.FileName);

            // A missing raster storage names the operator action; anything else stays generic.
            var unavailable = ex is RasterStorageUnavailableException ? ex.Message : null;
            ReportProgress(progress, operationId, startedAt, RasterImportPhase.Failed, OperationStatus.Failed,
                unavailable ?? "Import failed due to an internal error", completedAt: DateTimeOffset.UtcNow,
                errorMessage: unavailable ?? "Internal server error", warnings: warnings);

            throw;
        }
    }

    // A feature-only install has no raster tables: refuse with the operator action before
    // the schema floor, which would otherwise report them as missing schema. A disabled GDAL
    // driver makes PostGIS reject every file as unreadable, so it is named before the insert.
    private async Task EnsureRasterStorageAsync(
        DbConnection connection,
        RasterImportRequest request,
        CancellationToken cancellationToken)
    {
        if (!await PostgresRasterStorageProbe.IsInstalledAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            throw new RasterStorageUnavailableException();
        }

        await _schemaGuard.VerifyRequirementAsync(
            connection,
            DatabaseSchemaRequirement.RasterExternalStorage,
            cancellationToken).ConfigureAwait(false);

        await EnsureGdalDriversEnabledAsync(connection, [ReaderDriver(request.Format)], cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task EnsureGdalDriversEnabledAsync(
        DbConnection connection,
        IReadOnlyCollection<string> requiredDrivers,
        CancellationToken cancellationToken)
    {
        var disabledDrivers = await PostgresRasterGdalDriverProbe.FindDisabledAsync(
            connection, requiredDrivers, cancellationToken).ConfigureAwait(false);
        if (disabledDrivers.Count > 0)
        {
            throw RasterStorageUnavailableException.ForDisabledGdalDrivers(disabledDrivers);
        }
    }

    internal static string ReaderDriver(SupportedRasterFormat format) => format switch
    {
        SupportedRasterFormat.PngWorldFile => PostgresRasterGdalDriverProbe.Png,
        SupportedRasterFormat.JpegWorldFile => PostgresRasterGdalDriverProbe.Jpeg,
        _ => PostgresRasterGdalDriverProbe.GeoTiff,
    };

    // =============================================================================
    // Validation
    // =============================================================================

    private static void ValidateRequest(RasterImportRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.FilePath))
        {
            throw new RasterImportRequestException("File path is required.");
        }

        if (!File.Exists(request.FilePath))
        {
            throw new FileNotFoundException("Staged raster file not found.", request.FilePath);
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new RasterImportRequestException("Raster name is required.");
        }

        // World-file formats always require a world file for the geotransform.
        // An explicit SRID is supplemental (overrides .prj detection) but cannot
        // replace the world file â€” without it pixels map 1:1 to CRS units which is
        // almost certainly wrong.
        if (request.Format is SupportedRasterFormat.PngWorldFile or SupportedRasterFormat.JpegWorldFile &&
            string.IsNullOrWhiteSpace(request.WorldFileContent))
        {
            throw new RasterImportRequestException(
                $"{request.Format} imports require a world file (.pgw/.jgw/.tfw) for georeferencing. " +
                "An explicit SRID can optionally accompany the world file to override CRS detection.");
        }

        // COG is a valid TIFF â€” same import path as GeoTIFF.
        // PostGIS ST_FromGDALRaster handles COG files correctly (reads base resolution).
        // COG internal overviews are not preserved as separate entities in PostGIS;
        // tile pre-generation at configured zoom levels provides the overview mechanism.
    }

    private static void ValidateFileContent(byte[] fileBytes, RasterImportRequest request)
    {
        if (fileBytes.Length == 0)
        {
            throw new RasterImportRequestException("Raster file is empty.");
        }

        if (!HasFormatSignature(fileBytes, request.Format))
        {
            throw new RasterImportRequestException(new RasterImportRefusal(
                $"File '{request.FileName}' is not a {FormatName(request.Format)} file: its content does not start with a {FormatName(request.Format)} signature.",
                RasterImportFailureKind.UnsupportedContent));
        }

        if (RasterImportDimensions.FindRefusal(fileBytes, request.Format) is { } tooLarge)
        {
            throw new RasterImportRequestException(tooLarge);
        }
    }

    private static bool HasFormatSignature(byte[] fileBytes, SupportedRasterFormat format)
    {
        var content = fileBytes.AsSpan();
        return format switch
        {
            SupportedRasterFormat.GeoTiff or SupportedRasterFormat.CloudOptimizedGeoTiff =>
                content.StartsWith(_tiffLittleEndian) || content.StartsWith(_tiffBigEndian)
                || content.StartsWith(_bigTiffLittleEndian) || content.StartsWith(_bigTiffBigEndian),
            SupportedRasterFormat.PngWorldFile => content.StartsWith(PngSignature),
            SupportedRasterFormat.JpegWorldFile => content.StartsWith(_jpegSoiMarker),
            _ => true,
        };
    }

    private static string FormatName(SupportedRasterFormat format) => format switch
    {
        SupportedRasterFormat.PngWorldFile => "PNG",
        SupportedRasterFormat.JpegWorldFile => "JPEG",
        _ => "TIFF",
    };

    private static bool IsRasterDataError(PostgresException ex)
        => ex.SqlState == "XX000" &&
           (ex.MessageText.Contains("rt_raster", StringComparison.OrdinalIgnoreCase) ||
            ex.MessageText.Contains("ST_FromGDALRaster", StringComparison.OrdinalIgnoreCase) ||
            ex.MessageText.Contains("GDAL", StringComparison.OrdinalIgnoreCase));

    // =============================================================================
    // Data operations
    // =============================================================================

    // NOTE: ST_FromGDALRaster requires the complete raster byte payload as a single parameter;
    // there is no streaming overload. The direct-import admission check above keeps that
    // allocation under MaxDirectRasterImportSize. Larger rasters must use the durable staged
    // loader rather than passing through the serving process.
    private static async Task<byte[]> ReadFileBytesAsync(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var admittedLength = stream.Length;
        if (admittedLength > FileSizeConstants.MaxDirectRasterImportSize)
        {
            throw new RasterImportRequestException(new RasterImportRefusal(
                "Raster exceeds the 50 MiB synchronous PostGIS import limit and requires durable staged import.",
                RasterImportFailureKind.TooLarge));
        }

        var fileBytes = new byte[checked((int)admittedLength)];
        await stream.ReadExactlyAsync(fileBytes, cancellationToken).ConfigureAwait(false);

        // Do not permit a concurrently growing file to bypass the pre-allocation length check.
        var trailingByte = new byte[1];
        if (await stream.ReadAsync(trailingByte, cancellationToken).ConfigureAwait(false) != 0)
        {
            throw new RasterImportRequestException(new RasterImportRefusal(
                "Raster changed while being admitted and requires durable staged import.",
                RasterImportFailureKind.TooLarge));
        }

        return fileBytes;
    }

    internal readonly record struct WorldFileGeoReference
    {
        public required double CornerX { get; init; }
        public required double CornerY { get; init; }
        public required double ScaleX { get; init; }
        public required double ScaleY { get; init; }
        public required double SkewX { get; init; }
        public required double SkewY { get; init; }
    }

    private sealed record PreparedIngest
    {
        public byte[] FileBytes { get; init; } = [];
        public WorldFileGeoReference? GeoReference { get; init; }
        public int? TargetSrid { get; init; }
    }

    private async Task<PreparedIngest> PrepareIngestAsync(
        RasterImportRequest request,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var isGeoTiff = request.Format is SupportedRasterFormat.GeoTiff or SupportedRasterFormat.CloudOptimizedGeoTiff;
        WorldFileGeoReference? geoReference = null;
        var srid = request.Srid;
        if (!isGeoTiff)
        {
            geoReference = ParseWorldFileGeoReference(request.WorldFileContent);
            if (srid == null && !string.IsNullOrWhiteSpace(request.PrjFileContent))
            {
                srid = await _crsDetectionService.DetectFromPrjAsync(request.PrjFileContent, cancellationToken).ConfigureAwait(false);
                if (srid == null)
                {
                    warnings.Add("Could not resolve SRID from .prj file content. Set 'srid' explicitly.");
                }
            }
        }

        return new PreparedIngest { GeoReference = geoReference, TargetSrid = srid };
    }

    private async Task<long> InsertRasterDataAsync(
        DbConnection connection,
        DbTransaction transaction,
        RasterImportRequest request,
        PreparedIngest ingest,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;

        var rasterExpr = "ST_FromGDALRaster(@rasterData)";
        if (ingest.GeoReference is { } geoRef)
        {
            rasterExpr = $"ST_SetGeoReference({rasterExpr}, @cornerX, @cornerY, @scaleX, @scaleY, @skewX, @skewY)";
            command.AddParameter("@cornerX", geoRef.CornerX);
            command.AddParameter("@cornerY", geoRef.CornerY);
            command.AddParameter("@scaleX", geoRef.ScaleX);
            command.AddParameter("@scaleY", geoRef.ScaleY);
            command.AddParameter("@skewX", geoRef.SkewX);
            command.AddParameter("@skewY", geoRef.SkewY);
        }

        if (ingest.TargetSrid.HasValue)
        {
            rasterExpr = $"ST_SetSRID({rasterExpr}, @srid)";
            command.AddParameter("@srid", ingest.TargetSrid.Value);
        }

        command.CommandText = $"""
            SELECT {_blocks.InsertRasterFunction}(
                @layerId,
                @name,
                {rasterExpr},
                @description,
                @acquisitionDate,
                @secondBandIsAlpha)
            """;

        command.AddParameter("@layerId", request.LayerId);
        command.AddParameter("@name", request.Name);
        command.AddParameter("@description", (object?)request.Description ?? DBNull.Value);
        command.AddParameter("@acquisitionDate", request.AcquisitionDate.HasValue ? (object)request.AcquisitionDate.Value : DBNull.Value);
        command.AddParameter("@rasterData", ingest.FileBytes);
        command.AddParameter("@secondBandIsAlpha", RasterFileAlpha.SecondBandIsAlpha(ingest.FileBytes));

        var rasterId = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        if (RasterFileAlpha.FourthBandIsAlpha(ingest.FileBytes))
        {
            await RecordFourthBandAlphaAsync(transaction, rasterId, cancellationToken).ConfigureAwait(false);
        }

        return rasterId;
    }

    private async Task RecordFourthBandAlphaAsync(
        DbTransaction transaction,
        long rasterId,
        CancellationToken cancellationToken)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE {_rasterDataTable} SET fourth_band_is_alpha = TRUE WHERE id = @rasterId";
        command.AddParameter("@rasterId", rasterId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task TryRollbackAsync(DbTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Npgsql can dispose the transaction while surfacing the original
            // PostGIS/GDAL exception. Do not mask the user-input failure.
        }
        catch (InvalidOperationException)
        {
            // The provider may already have aborted the transaction after a
            // server-side raster error. Preserve the original failure path.
        }
    }

    // Identifier used for the best-effort-phase savepoints. Constant (only one best-effort
    // phase is in flight at a time) so the SET/RELEASE/ROLLBACK TO names always match.
    private const string BestEffortSavepointName = "honua_raster_best_effort";

    private static async Task RunBestEffortPhaseAsync(
        DbConnection connection,
        DbTransaction transaction,
        Func<Task> work,
        Func<PostgresException, string> warningFactory,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        await ExecuteSavepointCommandAsync(
            connection, transaction, $"SAVEPOINT {BestEffortSavepointName}", cancellationToken).ConfigureAwait(false);
        try
        {
            await work().ConfigureAwait(false);
            await ExecuteSavepointCommandAsync(
                connection, transaction, $"RELEASE SAVEPOINT {BestEffortSavepointName}", cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex)
        {
            // Roll the failed statement back to the savepoint so the import transaction is
            // usable again (clearing the 25P02 abort state), then downgrade to a warning.
            await ExecuteSavepointCommandAsync(
                connection, transaction, $"ROLLBACK TO SAVEPOINT {BestEffortSavepointName}", cancellationToken).ConfigureAwait(false);
            await ExecuteSavepointCommandAsync(
                connection, transaction, $"RELEASE SAVEPOINT {BestEffortSavepointName}", cancellationToken).ConfigureAwait(false);
            warnings.Add(warningFactory(ex));
        }
    }

    private static async Task ExecuteSavepointCommandAsync(
        DbConnection connection,
        DbTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task AcquireLayerImportLockAsync(
        DbConnection connection,
        DbTransaction transaction,
        int layerId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT pg_advisory_xact_lock(@namespace, @layerId);";
        command.AddParameter("@namespace", RasterImportLayerLockNamespace);
        command.AddParameter("@layerId", layerId);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<(int Width, int Height, int BandCount, int Srid)> ReadRasterMetadataAsync(
        DbConnection connection,
        DbTransaction transaction,
        long rasterId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT width, height, band_count, srid
            FROM {_rasterDataTable}
            WHERE id = @rasterId
            """;
        command.AddParameter("@rasterId", rasterId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Raster {rasterId} not found after insert.");
        }

        return (
            reader.GetInt32(reader.GetOrdinal("width")),
            reader.GetInt32(reader.GetOrdinal("height")),
            reader.GetInt32(reader.GetOrdinal("band_count")),
            reader.GetInt32(reader.GetOrdinal("srid")));
    }

    private async Task<string?> CheckLayerHomogeneityAsync(
        DbConnection connection,
        DbTransaction transaction,
        int layerId,
        long newRasterId,
        int newSrid,
        int newBandCount,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT COUNT(*) AS existing_count,
                   MIN(srid) AS min_srid,
                   MAX(srid) AS max_srid,
                   MIN(band_count) AS min_bands,
                   MAX(band_count) AS max_bands
            FROM {_rasterDataTable}
            WHERE layer_id = @layerId AND id <> @newRasterId
            """;
        command.AddParameter("@layerId", layerId);
        command.AddParameter("@newRasterId", newRasterId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var existingCount = reader.GetInt64(0);
        if (existingCount == 0)
        {
            return null;
        }

        var minSrid = reader.GetInt32(1);
        var maxSrid = reader.GetInt32(2);
        var minBands = reader.GetInt32(3);
        var maxBands = reader.GetInt32(4);

        if (minSrid != maxSrid || minBands != maxBands)
        {
            PostgresRasterImportLog.HomogeneityRejected(_logger, layerId, newSrid, newBandCount, minSrid, minBands);
            return $"Layer {layerId} already contains heterogeneous rasters " +
                   $"(SRID range {minSrid}..{maxSrid}, BandCount range {minBands}..{maxBands}). " +
                   "Mosaic compositing requires homogeneity; reload the layer with consistent inputs.";
        }

        if (minSrid == newSrid && minBands == newBandCount)
        {
            return null;
        }

        PostgresRasterImportLog.HomogeneityRejected(_logger, layerId, newSrid, newBandCount, minSrid, minBands);
        return $"Layer {layerId} requires raster homogeneity for mosaic compositing. " +
               $"Expected SRID={minSrid}, BandCount={minBands}; " +
               $"upload has SRID={newSrid}, BandCount={newBandCount}.";
    }

    internal static WorldFileGeoReference? ParseWorldFileGeoReference(string? worldFileContent)
    {
        if (string.IsNullOrWhiteSpace(worldFileContent))
        {
            return null;
        }

        var lines = worldFileContent.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 6)
        {
            throw new RasterImportRequestException("World file must contain exactly 6 lines of georeferencing parameters.");
        }

        var values = new double[6];
        for (var i = 0; i < 6; i++)
        {
            if (!double.TryParse(lines[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out values[i]))
            {
                throw new RasterImportRequestException("World file contains invalid numeric values.");
            }
        }

        return BuildWorldFileGeoReference(values);
    }

    private static WorldFileGeoReference BuildWorldFileGeoReference(double[] values)
    {
        const double MinPixelScaleMagnitude = 1e-9;
        double scaleX = values[0], skewY = values[1], skewX = values[2], scaleY = values[3], upperLeftX = values[4], upperLeftY = values[5];
        if (!values.All(double.IsFinite))
        {
            throw new RasterImportRequestException("World file values must be finite.");
        }

        if (Math.Abs(scaleX) < MinPixelScaleMagnitude || Math.Abs(scaleY) < MinPixelScaleMagnitude)
        {
            throw new RasterImportRequestException("World file pixel scale (lines 1 and 4) must be non-zero and finite.");
        }

        var cornerX = upperLeftX - scaleX / 2.0 - skewX / 2.0;
        var cornerY = upperLeftY - skewY / 2.0 - scaleY / 2.0;
        if (!double.IsFinite(cornerX) || !double.IsFinite(cornerY))
        {
            throw new RasterImportRequestException("World file computed corner coordinates must be finite.");
        }

        return new WorldFileGeoReference
        {
            CornerX = cornerX,
            CornerY = cornerY,
            ScaleX = scaleX,
            ScaleY = scaleY,
            SkewX = skewX,
            SkewY = skewY,
        };
    }

    private async Task<int> ComputeAndStoreStatisticsAsync(
        DbConnection connection,
        DbTransaction transaction,
        long rasterId,
        int bandCount,
        IProgress<RasterImportProgress>? progress,
        string operationId,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = BuildComputeStatisticsSql();
        command.AddParameter("@rasterId", rasterId);
        command.AddParameter("@bandCount", bandCount);

        var rowsInserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        ReportProgress(progress, operationId, startedAt, RasterImportPhase.ComputingStatistics, OperationStatus.Processing,
            $"Computed statistics for {rowsInserted} bands", rasterId: rasterId,
            bandsProcessed: rowsInserted, totalBands: bandCount);

        return rowsInserted;
    }

    private string BuildComputeStatisticsSql() => $"""
        WITH per_band AS MATERIALIZED (
            SELECT g.band_num, {_blocks.NativeBandStatistics("r", "g.band_num")} AS stats,
                   r.width::bigint * r.height::bigint AS total_pixels
            FROM {_rasterDataTable} r
            CROSS JOIN generate_series(1, @bandCount) AS g(band_num)
            WHERE r.id = @rasterId
        )
        INSERT INTO {_rasterStatisticsTable} (raster_data_id, band_number, min_value, max_value, mean_value, std_dev, valid_pixel_count, nodata_pixel_count)
        SELECT @rasterId, band_num,
               (stats).min, (stats).max, (stats).mean, (stats).stddev,
               (stats).count, total_pixels - (stats).count
        FROM per_band
        """;

    private async Task<int> GenerateAndStoreTilesAsync(
        DbConnection connection,
        DbTransaction transaction,
        long rasterId,
        int sourceSrid,
        int[] zoomLevels,
        IProgress<RasterImportProgress>? progress,
        string operationId,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        var totalTiles = 0;
        // Geographic +-90 corners fail bare ST_Transform to EPSG:3857, and projected rasters
        // crossing the antimeridian wrap across both edges unless split at +-180 first.
        var tileCandidates = RasterGridFrameSql.MercatorTileCandidates("r.envelope", sourceSrid);

        // Import has already persisted all band statistics in this transaction. Use the same
        // display stretch as dynamic tiles, without rescanning the raster for every tile.
        var statistics = new List<RasterStatistics>();
        await using (var statisticsCommand = connection.CreateCommand())
        {
            statisticsCommand.Transaction = transaction;
            statisticsCommand.CommandText = $"""
                SELECT rs.band_number, rs.min_value, rs.max_value, rd.pixel_type
                FROM {_rasterStatisticsTable} rs
                INNER JOIN {_rasterDataTable} rd ON rd.id = rs.raster_data_id
                WHERE rs.raster_data_id = @rasterId ORDER BY rs.band_number
                """;
            statisticsCommand.AddParameter("@rasterId", rasterId);
            await using var reader = await statisticsCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                statistics.Add(new RasterStatistics
                {
                    Band = reader.GetInt32(0),
                    MinValue = reader.IsDBNull(1) ? null : reader.GetDouble(1),
                    MaxValue = reader.IsDBNull(2) ? null : reader.GetDouble(2),
                    PixelType = reader.IsDBNull(3) ? null : reader.GetString(3)
                });
            }
        }
        var stretchBounds = DefaultDisplayStretch.Resolve([.. statistics]);
        await RasterTileExecution.DisableJitAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        foreach (var zoom in zoomLevels)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;

            var envelope = zoom == 0
                ? "ST_TileEnvelope(0, 0, 0)"
                : "ST_TileEnvelope(@zoom, t.x, t.y)";
            var grid = $"""
                ST_MakeEmptyRaster(256, 256,
                    ST_XMin({envelope}), ST_YMax({envelope}),
                    (ST_XMax({envelope}) - ST_XMin({envelope})) / 256.0,
                    -((ST_YMax({envelope}) - ST_YMin({envelope})) / 256.0),
                    0.0, 0.0, 3857)
                """;
            var pixels = _blocks.RequestWindow("r", envelope, new RasterOutputSize(256, 256));
            var framedRaster = RasterCorrectedNearestSql.SampleOverRaster("tile_source.pixels", grid, "r.convex_hull");
            var displayRaster = PostgresRasterStore.BuildTileDisplayRasterExpression(
                framedRaster, grid, RasterFormat.PNG, stretchBounds,
                RecordedAlphaSql.For(_rasterDataTable, "id = @rasterId"));
            // Keep one encoded payload per tile for both the body and its digest. OFFSET 0
            // prevents expression flattening without materializing an entire zoom's tiles.
            var encodedTile = $"(SELECT ST_AsGDALRaster({displayRaster}, 'PNG') AS tile_data OFFSET 0)";

            if (zoom == 0)
            {
                // Zoom 0 has exactly one tile (0,0) covering the entire world.
                // Handle separately because the general formula uses (1 << (zoom-1))
                // which is undefined for negative shift counts in PostgreSQL.
                // Build a 256Ã—256 reference raster aligned to the z=0 tile envelope so the
                // seeded tile covers exactly the world bbox (not just the raster's own extent
                // stretched to fill the tile, which misregisters partial-world datasets).
                command.CommandText = $"""
                    INSERT INTO {_rasterTilesTable} (raster_data_id, zoom_level, tile_x, tile_y, tile_data, content_type,
                        renderer_version, renderer_payload_sha256)
                    SELECT @rasterId, 0, 0, 0,
                        encoded.tile_data, 'image/png', @rendererVersion, sha256(encoded.tile_data)
                    FROM {_rasterDataTable} r
                    CROSS JOIN LATERAL (SELECT {pixels} AS pixels) AS tile_source
                    CROSS JOIN LATERAL {encodedTile} encoded
                    WHERE r.id = @rasterId
                      AND encoded.tile_data IS NOT NULL
                    ON CONFLICT (raster_data_id, zoom_level, tile_x, tile_y) DO UPDATE SET
                        tile_data = EXCLUDED.tile_data,
                        renderer_version = EXCLUDED.renderer_version,
                        renderer_payload_sha256 = EXCLUDED.renderer_payload_sha256,
                        created_at = NOW()
                    """;
                command.AddParameter("@rasterId", rasterId);
            }
            else
            {
                // Generate tiles for this zoom level using ST_TileEnvelope.
                // Compute which tiles intersect the raster extent, then resample each onto a
                // 256Ã—256 reference raster aligned exactly to ST_TileEnvelope(z,x,y) in
                // EPSG:3857. Uncovered pixels become nodata rather than being stretched to fill
                // the frame â€” fixing the spatial misregistration the previous ST_Clip+ST_Resize
                // approach produced for edge tiles and non-3857 source rasters.
                command.CommandText = $"""
                    INSERT INTO {_rasterTilesTable} (raster_data_id, zoom_level, tile_x, tile_y, tile_data, content_type,
                        renderer_version, renderer_payload_sha256)
                    SELECT @rasterId, @zoom, t.x, t.y,
                        encoded.tile_data, 'image/png', @rendererVersion, sha256(encoded.tile_data)
                    FROM {_rasterDataTable} r
                    CROSS JOIN LATERAL ({tileCandidates}) t
                    CROSS JOIN LATERAL (SELECT {pixels} AS pixels) AS tile_source
                    CROSS JOIN LATERAL {encodedTile} encoded
                    WHERE r.id = @rasterId
                      AND {RasterBlockSql.MeetsWindow("r", "ST_TileEnvelope(@zoom, t.x, t.y)")}
                      AND encoded.tile_data IS NOT NULL
                    ON CONFLICT (raster_data_id, zoom_level, tile_x, tile_y) DO UPDATE SET
                        tile_data = EXCLUDED.tile_data,
                        renderer_version = EXCLUDED.renderer_version,
                        renderer_payload_sha256 = EXCLUDED.renderer_payload_sha256,
                        created_at = NOW()
                    """;
                command.AddParameter("@rasterId", rasterId);
                command.AddParameter("@zoom", zoom);
            }

            command.AddParameter("@rendererVersion", RasterCorrectedNearestSql.RendererVersion);
            var tilesInserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            totalTiles += tilesInserted;

            ReportProgress(progress, operationId, startedAt, RasterImportPhase.GeneratingTiles, OperationStatus.Processing,
                $"Generated {totalTiles} tiles (zoom {zoom}: {tilesInserted})",
                rasterId: rasterId, tilesGenerated: totalTiles);
        }

        return totalTiles;
    }

    // =============================================================================
    // Overview pyramids
    // =============================================================================

    private async Task GenerateAndStoreOverviewsAsync(
        DbConnection connection,
        DbTransaction transaction,
        long rasterId,
        int sourceSrid,
        int[] overviewFactors,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        // Distinct, ascending, power-of-two-ish factors >= 2. Anything < 2 cannot coarsen.
        var factors = overviewFactors.Where(f => f >= 2).Distinct().Order().ToArray();
        if (factors.Length == 0)
        {
            return;
        }

        var built = 0;
        foreach (var factor in factors)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Best-effort: a missing raster_overviews table (schema predates migration 061) or any
            // PostGIS/GDAL quirk (ST_Transform/ST_Rescale behaviour varying by server build) must
            // NOT abort the import transaction. Each factor runs inside its own savepoint so a
            // failure rolls back to the savepoint and downgrades to a warning, leaving the
            // transaction usable for the next factor and the remaining import phases.
            await RunBestEffortPhaseAsync(
                connection,
                transaction,
                async () =>
                {
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandTimeout = OverviewComputeTimeoutSeconds;
                    // Reproject the source to the tile CRS once, then rescale to factor x its 3857
                    // ground resolution. ground_resolution caches the resulting metres/pixel so the
                    // read path can pick a level without detoasting the raster payload. The factor is
                    // skipped when it would not coarsen the source (target res <= source res).
                    var mercatorRaster = RasterWebMercatorSql.BuildRasterExpression(_blocks.All("r"), sourceSrid);
                    command.CommandText = $"""
                        WITH src AS (
                            SELECT {mercatorRaster} AS rast
                            FROM {_rasterDataTable} r
                            WHERE r.id = @rasterId
                        ),
                        scaled AS (
                            SELECT
                                GREATEST(abs(ST_ScaleX(rast)) * @factor, abs(ST_ScaleX(rast))) AS target_res,
                                rast
                            FROM src
                        )
                        INSERT INTO {_rasterOverviewsTable} (raster_data_id, overview_factor, raster, ground_resolution)
                        SELECT @rasterId, @factor,
                               ST_Rescale(rast, target_res, -target_res, 'NearestNeighbor'),
                               target_res
                        FROM scaled
                        WHERE target_res > abs(ST_ScaleX(rast))
                        ON CONFLICT (raster_data_id, overview_factor) DO UPDATE SET
                            raster = EXCLUDED.raster,
                            ground_resolution = EXCLUDED.ground_resolution,
                            created_at = NOW()
                        """;
                    command.AddParameter("@rasterId", rasterId);
                    command.AddParameter("@factor", factor);

                    built += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                },
                ex => ex.SqlState == PostgresErrorCodes.UndefinedTable
                    ? "Overview pyramid build skipped: raster_overviews table is not provisioned (apply migration 061)."
                    : $"Overview pyramid build skipped for factor {factor}: {ex.SqlState}.",
                warnings,
                cancellationToken).ConfigureAwait(false);
        }

        PostgresRasterImportLog.OverviewsBuilt(_logger, rasterId, built, factors.Length);
    }

    // Building a pyramid level runs ST_Rescale across the full raster; give it the same generous
    // budget the statistics backfill uses so county-scale imagery finishes within the import.
    private const int OverviewComputeTimeoutSeconds = 300;

    // =============================================================================
    // Footprint / seamline store
    // =============================================================================

    private async Task GenerateAndStoreFootprintAsync(
        DbConnection connection,
        DbTransaction transaction,
        long rasterId,
        int srid,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        // Best-effort: a missing raster_footprints table (schema predates migration 062) or any
        // PostGIS/GDAL quirk (ST_ConvexHull behaviour varying by server build) must NOT abort the
        // import transaction. The work runs inside a savepoint so a failure rolls back to the
        // savepoint and downgrades to a warning, leaving the transaction usable for the commit.
        await RunBestEffortPhaseAsync(
            connection,
            transaction,
            async () =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"""
                    INSERT INTO {_rasterFootprintsTable} (raster_data_id, footprint, seamline, srid, updated_at)
                    SELECT @rasterId, hull, hull, @srid, NOW()
                    FROM (
                        SELECT convex_hull AS hull
                        FROM {_rasterDataTable}
                        WHERE id = @rasterId
                    ) AS f
                    WHERE hull IS NOT NULL
                    ON CONFLICT (raster_data_id) DO UPDATE SET
                        footprint = EXCLUDED.footprint,
                        seamline = EXCLUDED.seamline,
                        srid = EXCLUDED.srid,
                        updated_at = NOW()
                    """;
                command.AddParameter("@rasterId", rasterId);
                command.AddParameter("@srid", srid);

                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            ex => ex.SqlState == PostgresErrorCodes.UndefinedTable
                ? "Footprint/seamline store skipped: raster_footprints table is not provisioned (apply migration 062)."
                : $"Footprint/seamline store skipped: {ex.SqlState}.",
            warnings,
            cancellationToken).ConfigureAwait(false);
    }

    // =============================================================================
    // Progress reporting
    // =============================================================================

    private static void ReportProgress(
        IProgress<RasterImportProgress>? progress,
        string operationId,
        DateTimeOffset startedAt,
        RasterImportPhase phase,
        OperationStatus status,
        string currentPhase,
        long? rasterId = null,
        int bandsProcessed = 0,
        int? totalBands = null,
        int tilesGenerated = 0,
        int? totalTiles = null,
        double? percentComplete = null,
        DateTimeOffset? completedAt = null,
        string? errorMessage = null,
        IReadOnlyList<string>? warnings = null)
    {
        progress?.Report(new RasterImportProgress
        {
            OperationId = operationId,
            Phase = phase,
            Status = status,
            CurrentPhase = currentPhase,
            RasterId = rasterId,
            BandsProcessed = bandsProcessed,
            TotalBands = totalBands,
            TilesGenerated = tilesGenerated,
            TotalTiles = totalTiles,
            PercentComplete = percentComplete,
            StartedAt = startedAt,
            CompletedAt = completedAt,
            ErrorMessage = errorMessage,
            Warnings = warnings ?? []
        });
    }
}

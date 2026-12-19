// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using FileGdb = Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using NetTopologySuite.Features;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService : IFileImportService
{
    // Local ActivitySource named "Honua" for TracerProvider correlation,
    // matching the convention already used by PostgresAnomalyAnalyzer in this project.
    private static readonly ActivitySource _activitySource = new("Honua", "1.0.0");

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ICrsDetectionService _crsDetectionService;
    private readonly IFileFormatDetectionService _formatDetectionService;
    private readonly ImportLimits _limits;
    private readonly StreamingGeoJsonReader _geoJsonReader;
    private readonly IPerformanceMonitor _performanceMonitor;
    private readonly ILogger<StreamingFileImportService> _logger;
    private readonly Honua.Core.Features.Infrastructure.Abstractions.ICloudFileStorage? _cloudStorage;
    private readonly PostgresSchemaConfiguration _schemaConfiguration;
    private readonly IDatumTransformationCatalog? _datumTransformationCatalog;
    private readonly PostgresSessionLockConnections _sessionLockConnections;

    private const string CreateImportTableSql = "SELECT honua.create_import_table(@schema_name, @table_name, @target_srid)";
    private const string EnsureImportTableSql = "SELECT honua.ensure_import_table(@schema_name, @table_name, @target_srid)";
    private const string CreateImportStagingTableSql = "SELECT honua.create_import_staging_table(@schema_name, @table_name, @target_srid)";
    private const string SwapImportTableSql = "SELECT honua.swap_import_table(@schema_name, @table_name)";
    private const string DropImportStagingTableSql = "SELECT honua.drop_import_staging_table(@schema_name, @table_name)";
    private const string EnsureImportUpsertKeySql = "SELECT honua.ensure_import_upsert_key(@schema_name, @table_name, @key_columns)";
    private const string InsertImportFeatureSql = "SELECT honua.insert_import_feature(@schema_name, @table_name, @wkb, @source_srid, @target_srid, @properties)";
    private const string InsertImportFeatureWithDatumSql = "SELECT honua.insert_import_feature(@schema_name, @table_name, @wkb, @source_srid, @target_srid, @properties, @datum_pipeline)";
    private const string UpsertImportFeatureSql = "SELECT honua.upsert_import_feature(@schema_name, @table_name, @wkb, @source_srid, @target_srid, @properties, @key_columns)";
    private const string BulkUpsertImportFeaturesSql = "SELECT processed_count FROM honua.bulk_upsert_import_features(@schema_name, @table_name, @wkbs, @source_srids, @target_srid, @properties, @key_columns, @datum_source_srid, @datum_pipeline)";
    private const int CrsDetectionHeaderSize = 8192;
    private const long DefaultMaxArchiveEntryBytes = 500L * 1024 * 1024;
    private const long DefaultMaxArchiveExtractedBytes = 1024L * 1024 * 1024;
    private const double DefaultMaxArchiveCompressionRatio = 200d;
    private const string CsvWithoutGeometryWarning =
        "No geometry column was found, so the CSV was imported as a table without locations. To place points, name the "
        + "coordinate columns with longitudeColumn and latitudeColumn (for example POINT_X and POINT_Y) or add a WKT column "
        + "(wkt, geom, geometry or shape), and import again.";

    private static readonly CompositeFormat _partialImportWarningFormat =
        CompositeFormat.Parse("{0} row(s) failed while continue-on-error was enabled; previously imported rows were retained.");
    private static readonly CompositeFormat _csvUnparseableGeometryWarningFormat =
        CompositeFormat.Parse("{0} row(s) had a geometry value that could not be read as longitude/latitude numbers or as WKT, EWKT, or WKB; each raw value was preserved as an attribute and the row was imported without geometry.");
    private static readonly CompositeFormat _csvFallbackEncodingWarningFormat =
        CompositeFormat.Parse("The CSV text was not valid UTF-8 and no encoding was given, so it was read as {0}. If characters look wrong, import it again with the encoding option set to the encoding the file was saved in.");
    private static readonly CompositeFormat _shapefileFallbackEncodingWarningFormat =
        CompositeFormat.Parse("The shapefile declares no text encoding and its text was not valid UTF-8, so it was read as {0}. If characters look wrong, add a .cpg file naming the encoding the shapefile was saved in and import it again.");
    private static readonly CompositeFormat _shapefileMismatchedEncodingWarningFormat =
        CompositeFormat.Parse("The shapefile declares the text encoding {0}, but its text is not valid {0}, so it was read as {1}. If characters look wrong, correct the .cpg file to the encoding the shapefile was saved in and import it again.");
    private static readonly CompositeFormat _wktUnparseableGeometryWarningFormat =
        CompositeFormat.Parse("{0} record(s) could not be parsed as WKT, EWKT, or WKB and were skipped.");
    private static readonly CompositeFormat _csvGeocodeFailureWarningFormat =
        CompositeFormat.Parse("{0} row(s) had an address that could not be geocoded; each row was imported without geometry.");
    private static readonly CompositeFormat _repairedGeometryWarningFormat =
        CompositeFormat.Parse("{0} feature(s) had invalid geometry that was repaired before import: each outer ring and hole was fixed on its own, splitting self-intersections, and holes were cut from the area they lie in.");
    private static readonly CompositeFormat _skippedInvalidGeometryWarningFormat =
        CompositeFormat.Parse("{0} feature(s) were skipped because their geometry was invalid or exceeded geometry size limits (SkipInvalidGeometry is enabled).");
    private static readonly Regex _wktSridRegex = new(
        @"SRID\s*=\s*(\d+)\s*;",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool IsListableGeoPackageLayerName(string name)
        => name.Length <= MaxGeoPackageLayerNameLength && !name.Any(char.IsControl);

    public StreamingFileImportService(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ICrsDetectionService crsDetectionService,
        IFileFormatDetectionService formatDetectionService,
        IPerformanceMonitor performanceMonitor,
        ILogger<StreamingFileImportService> logger,
        ImportLimits? limits = null,
        Honua.Core.Features.Infrastructure.Abstractions.ICloudFileStorage? cloudStorage = null,
        PostgresSchemaConfiguration? schemaConfiguration = null,
        IDatumTransformationCatalog? datumTransformationCatalog = null,
        Microsoft.Extensions.Options.IOptions<PostgresSessionLockConnections>? sessionLockConnections = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _crsDetectionService = crsDetectionService ?? throw new ArgumentNullException(nameof(crsDetectionService));
        _formatDetectionService = formatDetectionService ?? throw new ArgumentNullException(nameof(formatDetectionService));
        _performanceMonitor = performanceMonitor ?? throw new ArgumentNullException(nameof(performanceMonitor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _limits = limits ?? ImportLimits.Default;
        _geoJsonReader = new StreamingGeoJsonReader(_limits);
        _cloudStorage = cloudStorage;
        _schemaConfiguration = schemaConfiguration ?? new PostgresSchemaConfiguration(
            PostgresSchemaConfiguration.DefaultMetadataSchema,
            PostgresSchemaConfiguration.DefaultDataSchema,
            [PostgresSchemaConfiguration.DefaultDataSchema, "public"]);
        _datumTransformationCatalog = datumTransformationCatalog;
        _sessionLockConnections = sessionLockConnections?.Value ?? PostgresSessionLockConnections.Pooled;
    }

    private string? ResolveImportDatumPipeline(
        int sourceSrid,
        int targetSrid,
        DatumAreaEnvelope? envelope = null)
    {
        if (sourceSrid == targetSrid || _datumTransformationCatalog is null)
        {
            return null;
        }

        if (envelope is { } area)
        {
            if (_datumTransformationCatalog.TryGetForEnvelope(
                    sourceSrid,
                    targetSrid,
                    area.West,
                    area.South,
                    area.East,
                    area.North,
                    out var areaSelection)
                && areaSelection.ProjPipeline is { Length: > 0 } areaPipeline)
            {
                return ProjPipelineInverter.Orient(areaPipeline, areaSelection.TransformForward);
            }

            if (_datumTransformationCatalog.HasAreaOfUse(sourceSrid, targetSrid))
            {
                // No region contains the envelope, or matching regions have equal priority.
                // Do not fall back to the CONUS NAD27 grid.
                return null;
            }
        }

        if (_datumTransformationCatalog.TryGetDefault(sourceSrid, targetSrid, out var selection)
            && selection.ProjPipeline is { Length: > 0 } pipeline)
        {
            return ProjPipelineInverter.Orient(pipeline, selection.TransformForward);
        }

        return null;
    }

    private static DatumAreaEnvelope? TryImportEnvelope(IReadOnlyList<IFeature> features, int sourceSrid)
    {
        if (!GeographicSridClassifier.IsGeographicSrid(sourceSrid))
        {
            return null;
        }

        double? west = null;
        double? south = null;
        double? east = null;
        double? north = null;
        // codeql[cs/linq/missed-select]: folds feature envelopes into one extent and skips null geometry
        foreach (var feature in features)
        {
            var envelope = feature.Geometry?.EnvelopeInternal;
            if (envelope is null || envelope.IsNull)
            {
                continue;
            }

            west = west is null ? envelope.MinX : Math.Min(west.Value, envelope.MinX);
            south = south is null ? envelope.MinY : Math.Min(south.Value, envelope.MinY);
            east = east is null ? envelope.MaxX : Math.Max(east.Value, envelope.MaxX);
            north = north is null ? envelope.MaxY : Math.Max(north.Value, envelope.MaxY);
        }

        return west is null || south is null || east is null || north is null
            ? null
            : new DatumAreaEnvelope(west.Value, south.Value, east.Value, north.Value);
    }

    public ImportLimits Limits => _limits;

    public SupportedFileFormat? DetectFormat(string fileName) => _formatDetectionService.DetectFormat(fileName);

    public string[] GetSupportedExtensions() => _formatDetectionService.GetSupportedExtensions();

    public Task<ImportResult> ImportFileAsync(ImportRequest request, CancellationToken cancellationToken = default)
        => ImportFileAsync(request, null, cancellationToken);

    public async Task<ImportResult> ImportFileAsync(
        ImportRequest request,
        IProgress<ImportProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        // Validate request has exactly one source: FileStream, CloudFileId, or LocalFilePath
        request.Validate();

        // Refuse a reserved target schema before any source is read or connection opened.
        _ = ResolveTargetSchema(request.TargetSchema);

        var stopwatch = Stopwatch.StartNew();
        var format = DetectFormat(request.FileName);
        var formatName = format?.ToString() ?? "unknown";
        var mode = progress == null ? "sync" : "background";
        var jobId = Guid.NewGuid().ToString("N")[..8];
        string[] warnings = [];
        if (request.LoadMode == ImportLoadMode.CreateValidated && !SupportsCreateOnly(format))
        {
            // Refuse before any staging table exists: only GeoJSON and CSV have complete create-only validation.
            return ImportResult.CreateFailure(request.TableName, format ?? SupportedFileFormat.GeoJson,
                CreateOnlyFormatMessage, stopwatch.Elapsed, warnings);
        }

        // Handle cloud storage file download if needed
        Stream? fileStream = null;
        Stream? ownedFileStream = null;
        long? totalBytes = null;
        long? bytesRead = null;
        var importedCount = 0;
        var failedCount = 0;
        var status = "failed";
        string? errorMessage = null;
        ImportResult result;
        ShapefileScratch? shapefileScratch = null;
        GeoPackageScratch? geoPackageScratch = null;
        KmzScratch? kmzScratch = null;
        FileGdbScratch? fileGdbScratch = null;
        GeoParquetScratch? geoParquetScratch = null;
        double? coordinateEpoch = null;
        FileStream? localFileStream = null;
        FileStream? geoPackageStream = null;
        FileStream? kmzStream = null;
        FileStream? fgbTempStream = null;
        PrefixedReadStream? prefixedStream = null;
        var startedLogged = false;

        try
        {
            if (request.UsesCloudStorage)
            {
                if (_cloudStorage == null)
                {
                    throw new InvalidOperationException("Cloud storage is not configured, but CloudFileId was provided.");
                }

                var metadata = await _cloudStorage.GetMetadataAsync(request.CloudFileId!, cancellationToken);
                var downloadStream = await _cloudStorage.DownloadAsync(request.CloudFileId!, cancellationToken);
                if (downloadStream == null)
                {
                    var cloudErrorMessage = "Failed to download file from cloud storage.";
                    return ImportResult.CreateFailure(
                        request.TableName,
                        format ?? SupportedFileFormat.GeoJson,
                        cloudErrorMessage,
                        stopwatch.Elapsed,
                        warnings,
                        ImportFailureCodes.ServerFault);
                }

                ownedFileStream = downloadStream;
                fileStream = ownedFileStream;
                totalBytes = metadata?.SizeBytes;
            }
            else if (request.UsesLocalFile)
            {
                var fileInfo = new FileInfo(request.LocalFilePath!);
                if (!fileInfo.Exists)
                {
                    throw new FileNotFoundException("Local staged import file was not found.", request.LocalFilePath);
                }

                localFileStream = OpenSequentialReadStream(request.LocalFilePath!);
                ownedFileStream = localFileStream;
                fileStream = localFileStream;
                totalBytes = fileInfo.Length;
            }
            else
            {
                fileStream = request.FileStream!;
                totalBytes = fileStream.CanSeek ? fileStream.Length : null;
            }

            ImportLog.ImportStarted(_logger, jobId, request.TableName, formatName, mode, totalBytes);
            startedLogged = true;
            if (format == null)
            {
                errorMessage = "Unsupported file format: " + Path.GetExtension(request.FileName);
                result = ImportResult.CreateFailure(
                    request.TableName,
                    SupportedFileFormat.GeoJson,
                    errorMessage,
                    stopwatch.Elapsed,
                    warnings);
                return result;
            }

            int? detectedSrid;
            if (format.Value == SupportedFileFormat.GeoPackage)
            {
                geoPackageScratch = await PrepareGeoPackageScratchAsync(fileStream, cancellationToken);
                var layers = await GetGeoPackageLayersAsync(geoPackageScratch.FilePath, cancellationToken);
                GeoPackageLayerInfo layer;
                try
                {
                    layer = ResolveGeoPackageImportLayer(layers, request.SourceLayer);
                }
                catch (InvalidDataException ex)
                {
                    errorMessage = SanitizeImportValidationMessage(ex);
                    result = ImportResult.CreateFailure(
                        request.TableName,
                        format.Value,
                        errorMessage,
                        stopwatch.Elapsed,
                        warnings);
                    return result;
                }

                detectedSrid = layer.Srid;

                if (ownedFileStream != null)
                {
                    await ownedFileStream.DisposeAsync();
                    ownedFileStream = null;
                }

                geoPackageStream = OpenSequentialReadStream(geoPackageScratch.FilePath);
                fileStream = geoPackageStream;
            }
            else if (format.Value == SupportedFileFormat.Shapefile)
            {
                if (!IsZipFileName(request.FileName))
                {
                    errorMessage = "Shapefile imports require a .zip containing .shp and .dbf files.";
                    result = ImportResult.CreateFailure(
                        request.TableName,
                        format.Value,
                        errorMessage,
                        stopwatch.Elapsed,
                        warnings);
                    return result;
                }

                shapefileScratch = await PrepareShapefileScratchAsync(
                    new ShapefileArchiveSource(fileStream, request.FileName) { SourceLayer = request.SourceLayer }, cancellationToken);
                detectedSrid = await _crsDetectionService.DetectFromShapefilePrjAsync(shapefileScratch.ShpPath, cancellationToken);
                warnings = shapefileScratch.AddEncodingWarning(warnings);
            }
            else if (format.Value == SupportedFileFormat.Kml && IsKmzFileName(request.FileName))
            {
                kmzScratch = await PrepareKmzScratchAsync(fileStream, cancellationToken);

                if (ownedFileStream != null)
                {
                    await ownedFileStream.DisposeAsync();
                    ownedFileStream = null;
                }

                kmzStream = OpenSequentialReadStream(kmzScratch.KmlPath);
                fileStream = kmzStream;
                detectedSrid = 4326;
            }
            else if (format.Value == SupportedFileFormat.FileGdb)
            {
                fileGdbScratch = await PrepareFileGdbScratchAsync(fileStream, cancellationToken);
                var layers = FileGdb.FileGdbReader.DiscoverLayers(fileGdbScratch.GdbPath, cancellationToken);
                if (layers.Length == 0)
                {
                    return ImportResult.CreateFailure(request.TableName, format.Value, "No features found in file", stopwatch.Elapsed);
                }

                FileGdb.FileGdbReader.FileGdbLayerInfo layer;
                try
                {
                    layer = FileGdb.FileGdbReader.ResolveImportLayer(layers, request.SourceLayer);
                }
                catch (InvalidDataException ex)
                {
                    errorMessage = ex.Message;
                    result = ImportResult.CreateFailure(
                        request.TableName,
                        format.Value,
                        errorMessage,
                        stopwatch.Elapsed,
                        warnings);
                    return result;
                }

                detectedSrid = await ResolveFileGdbSridAsync([layer], cancellationToken);
                warnings = FileGdb.FileGdbAdvancedConstructs.DetectWarnings(fileGdbScratch.GdbPath);
            }
            else if (format.Value == SupportedFileFormat.GeoParquet)
            {
                var prep = await PrepareGeoParquetImportAsync(
                    fileStream, jobId, request.TableName, warnings, cancellationToken);
                geoParquetScratch = prep.Scratch;
                warnings = prep.Warnings;
                if (prep.ErrorMessage != null)
                {
                    errorMessage = prep.ErrorMessage;
                    result = ImportResult.CreateFailure(
                        request.TableName, format.Value, errorMessage, stopwatch.Elapsed, warnings);
                    return result;
                }

                detectedSrid = prep.DetectedSrid;
                coordinateEpoch = prep.CoordinateEpoch;

                // If scratch created a new stream (non-seekable input), dispose the original
                if (geoParquetScratch!.ScratchDir != null && ownedFileStream != null)
                {
                    await ownedFileStream.DisposeAsync();
                    ownedFileStream = null;
                }

                fileStream = prep.Stream!;
            }
            else if (NeedsSeekableSource(format.Value) && !fileStream.CanSeek)
            {
                // GeoJSON and GeoServices JSON need a complete CRS inspection before validation (a declaration
                // can sit past the CRS-detection header); FlatGeobuf requires seeking to deserialize; CSV text
                // is checked for UTF-8 before it is read.
                fgbTempStream = await SpillToSeekableTempAsync(fileStream, cancellationToken);
                if (ownedFileStream != null)
                {
                    await ownedFileStream.DisposeAsync();
                    ownedFileStream = null;
                }

                fileStream = fgbTempStream;
                totalBytes = fgbTempStream.Length;
                ImportLog.SpilledToTempFile(_logger, totalBytes.Value);
                detectedSrid = await DetectCrsStreamingAsync(fileStream, format.Value, cancellationToken);
                // ReadHeader advances position; reset so Deserialize can read from the start.
                fileStream.Position = 0;
            }
            else
            {
                if (!fileStream.CanSeek)
                {
                    var header = await ReadHeaderAsync(fileStream, cancellationToken);
                    detectedSrid = header == null
                        ? null
                        : await DetectCrsFromHeaderAsync(header, format.Value, cancellationToken);
                    if (header != null && header.Length > 0)
                    {
                        prefixedStream = PrefixedReadStream.LeavingInnerOpen(header, fileStream);
                        fileStream = prefixedStream;
                    }
                }
                else
                {
                    // Detect CRS using streaming (doesn't load entire file)
                    detectedSrid = await DetectCrsStreamingAsync(fileStream, format.Value, cancellationToken);
                }
            }

            detectedSrid = ReadsOnlyMappedCsvColumns(format.Value, request.CsvOptions) ? null : detectedSrid;

            // FlatGeobuf CRS detection reads the binary header, advancing stream position.
            // Reset so Deserialize can read from the start (magic bytes at offset 0).
            if (format.Value == SupportedFileFormat.FlatGeobuf && fileStream.CanSeek)
            {
                fileStream.Position = 0;
            }

            var crsResolution = ResolveSourceCrs(new(request, format.Value, fileStream) { DetectedSrid = detectedSrid, Shapefile = shapefileScratch, Warnings = warnings });
            var sourceSrid = crsResolution.Srid;
            warnings = crsResolution.Warnings;
            var sourceCrsRefusal = crsResolution.RefusalMessage;
            var checksUndeclaredCrsInPass = crsResolution.ChecksUndeclaredCrsInPass;
            if (!sourceSrid.HasValue)
            {
                errorMessage = sourceCrsRefusal;
                var validationErrors = SourceSridRequiredIssues(errorMessage);
                result = ImportResult.CreateFailure(
                    request.TableName,
                    format.Value,
                    errorMessage,
                    stopwatch.Elapsed,
                    warnings,
                    ImportValidationErrorCodes.SourceSridRequired,
                    validationErrors);
                return result;
            }

            var targetSrid = request.TargetSrid ?? sourceSrid.Value;

            if (coordinateEpoch.HasValue &&
                (!detectedSrid.HasValue || sourceSrid.Value != targetSrid ||
                 sourceSrid.Value != detectedSrid.Value))
            {
                return ImportResult.CreateFailure(request.TableName, format.Value,
                    "Coordinate epoch requires a known source CRS and cannot be preserved through this CRS override or transformation; use the source storage CRS.",
                    stopwatch.Elapsed, warnings);
            }

            var sridValidationErrors = await ValidateImportSridsAsync(
                sourceSrid.Value,
                targetSrid,
                cancellationToken);
            if (sridValidationErrors.Count > 0)
            {
                errorMessage = sridValidationErrors[0].Message;
                result = ImportResult.CreateFailure(
                    request.TableName,
                    format.Value,
                    errorMessage,
                    stopwatch.Elapsed,
                    warnings,
                    sridValidationErrors[0].Code,
                    sridValidationErrors);
                return result;
            }

            // Non-fatal preflight issues (e.g. GeoJSON geometries that will be repaired by the
            // shared validity gate on import). Relayed on the successful result alongside the
            // per-row issues so callers still see them without the whole file being rejected.
            ImportValidationIssue[] preflightWarnings = [];
            if (format.Value == SupportedFileFormat.GeoJson)
            {
                var geoJsonValidation = await _geoJsonReader.ValidateAsync(fileStream, cancellationToken);
                if (FileRefusingGeoJsonIssue(geoJsonValidation) is { } issue)
                {
                    errorMessage = issue.Message;
                    result = ImportResult.CreateFailure(
                        request.TableName,
                        format.Value,
                        errorMessage,
                        stopwatch.Elapsed,
                        warnings,
                        issue.Code,
                        geoJsonValidation.Issues);
                    return result;
                }

                preflightWarnings = geoJsonValidation.Issues
                    .Where(i => i.Severity == ImportValidationSeverity.Warning)
                    .ToArray();
                warnings = geoJsonValidation.RootShapeWarning is { } rootShapeWarning ? [.. warnings, rootShapeWarning] : warnings;
            }

            // Report initial progress
            progress?.Report(ImportProgress.CreateInitial(
                jobId,
                request.TableName,
                format.Value,
                fileStream.CanSeek ? fileStream.Length : null,
                request.FileName,
                request.SourceKind,
                request.SourceUrl,
                request.CloudFileId,
                request.UploadId,
                warnings));

            // Stream features and insert in batches
            IReadOnlyList<ImportValidationIssue> rowIssues;
            int repairedCount;
            string physicalTableName;
            bool replacementBlocked;
            IReadOnlyList<ImportTypedColumn> typedColumns;
            ImportTargetChange? targetChange;
            string? keyField;
            (importedCount, failedCount, repairedCount, warnings, rowIssues, physicalTableName, replacementBlocked, typedColumns, targetSrid, targetChange, keyField) = await ImportStreamingAsync(
                new StreamingImportPlan(request, fileStream, format.Value)
                {
                    SourceSrid = sourceSrid.Value,
                    Warnings = warnings,
                    Progress = progress,
                    JobId = jobId,
                    ShapefileScratch = shapefileScratch,
                    FileGdbScratch = fileGdbScratch,
                    CoordinateEpoch = coordinateEpoch,
                    ChecksUndeclaredCrsInPass = checksUndeclaredCrsInPass,
                },
                cancellationToken);

            // A replace whose load dropped rows against an already-populated target never
            // promoted its staging sibling (see ImportStreamingAsync) — the live target is
            // unchanged. Report that truthfully rather than a complete success: the caller asked
            // to replace the whole dataset and got nothing applied instead.
            if (replacementBlocked)
            {
                errorMessage = $"Import failed: {failedCount} feature(s) could not be imported; " +
                    "the replace was not applied and the prior target is unchanged.";
                result = ImportResult.CreateFailure(
                    request.TableName,
                    format.Value,
                    errorMessage,
                    stopwatch.Elapsed,
                    warnings,
                    validationErrors: rowIssues) with
                {
                    FailedFeatureCount = failedCount
                };
                return result;
            }

            if (importedCount == 0)
            {
                if (failedCount > 0)
                {
                    errorMessage = FormattableString.Invariant(
                        $"Import failed: all {failedCount} feature(s) were skipped or rejected and no rows were loaded.");
                    result = ImportResult.CreateFailure(
                        request.TableName,
                        format.Value,
                        errorMessage,
                        stopwatch.Elapsed,
                        warnings,
                        ImportValidationErrorCodes.AllRowsFailed,
                        rowIssues) with
                    {
                        FailedFeatureCount = failedCount
                    };
                }
                else
                {
                    errorMessage = "No features found in file";
                    result = ImportResult.CreateFailure(
                        request.TableName,
                        format.Value,
                        errorMessage,
                        stopwatch.Elapsed,
                        warnings);
                }

                return result;
            }

            status = "success";
            result = ImportResult.CreateSuccess(
                request.TableName,
                format.Value,
                importedCount,
                detectedSrid,
                stopwatch.Elapsed,
                warnings,
                physicalTableName: physicalTableName,
                schema: ResolveTargetSchema(request.TargetSchema),
                repairedGeometryCount: repairedCount) with
            {
                FailedFeatureCount = failedCount,
                SourceSrid = sourceSrid.Value,
                StoredSrid = targetSrid,
                Reprojected = sourceSrid.Value != targetSrid,
                StorageCrsCoordinateEpoch = coordinateEpoch,
                // Per-row issues (e.g. CSV address rows that failed to geocode, or GeoJSON
                // geometries repaired by the validity gate) that did not block the import but should
                // be relayed to the caller alongside the warnings.
                ValidationErrors = preflightWarnings.Length == 0
                    ? rowIssues
                    : [.. preflightWarnings, .. rowIssues],
                TypedColumns = typedColumns,
                TargetChange = targetChange,
                KeyField = keyField
            };
            return result;
        }
        catch (ImportSridValidationException ex)
        {
            errorMessage = ex.Message;
            result = ImportResult.CreateFailure(request.TableName, format ?? SupportedFileFormat.GeoJson,
                errorMessage, stopwatch.Elapsed, warnings, ex.Issues[0].Code, ex.Issues);
            return result;
        }
        catch (CsvImportOptionsException ex)
        {
            // The caller-supplied CSV options could not be applied (missing/conflicting
            // columns or a geocoded-row cap overrun). The message is composed from the
            // caller's own option values and CSV header names, so it is client-safe.
            ImportLog.ImportFailedWithException(_logger, ex, jobId, request.TableName);
            errorMessage = ex.Message;
            result = ImportResult.CreateFailure(
                request.TableName,
                format ?? SupportedFileFormat.Csv,
                errorMessage,
                stopwatch.Elapsed,
                warnings,
                ImportValidationErrorCodes.CsvOptionsInvalid,
                [ImportValidationIssue.Create(ImportValidationErrorCodes.CsvOptionsInvalid, errorMessage)]);
            return result;
        }
        catch (OperationCanceledException)
        {
            // Preserve cancellation for UniversalImportJobService, which records the
            // terminal Cancelled state and uses a non-cancelled token for its receipt.
            // The metric and the finally log otherwise stay on the failed path.
            status = "cancelled";
            throw;
        }
        catch (ImportGeometryTooLargeException ex)
        {
            // A single feature exceeded the geometry size guard and the import is configured to
            // fail rather than skip. Surface a clear, machine-readable 413-style error with
            // remediation guidance instead of letting the oversized geometry crash the host.
            ImportLog.ImportFailedWithException(_logger, ex, jobId, request.TableName);
            errorMessage = SanitizeImportValidationMessage(ex);
            var geometryTooLargeIssues = new[]
            {
                ImportValidationIssue.Create(ImportValidationErrorCodes.GeometryTooLarge, errorMessage)
            };
            result = ImportResult.CreateFailure(
                request.TableName,
                format ?? SupportedFileFormat.GeoJson,
                errorMessage,
                stopwatch.Elapsed,
                warnings,
                ImportValidationErrorCodes.GeometryTooLarge,
                geometryTooLargeIssues);
            return result;
        }
        catch (ImportTableOwnershipException ex)
        {
            // Map before the generic handler. A missing code becomes "Import failed."
            // and the synchronous upload answers 200 instead of 409.
            ImportLog.ImportFailedWithException(_logger, ex, jobId, request.TableName);
            errorMessage = ImportTableOwnershipException.CreateSafeMessage(request.TableName);
            result = ImportResult.CreateFailure(
                request.TableName,
                format ?? SupportedFileFormat.GeoJson,
                errorMessage,
                stopwatch.Elapsed,
                warnings,
                errorCode: ImportTableOwnershipException.Code);
            return result;
        }
        catch (ImportTargetExistsException ex)
        {
            ImportLog.ImportFailedWithException(_logger, ex, jobId, request.TableName);
            errorMessage = ex.Message;
            result = ImportResult.CreateFailure(request.TableName, format ?? SupportedFileFormat.GeoJson, errorMessage,
                stopwatch.Elapsed, warnings, ImportValidationErrorCodes.TargetExists);
            return result;
        }
        catch (Exception ex) when (ex is UnreadableSourceAfterSkippedFeaturesException || IsUnreadableSource(ex))
        {
            // Preserve the specific message (e.g. "Row X in row group Y contains
            // invalid WKB geometry data") after stripping unsafe environment details.
            var skipped = ex as UnreadableSourceAfterSkippedFeaturesException;
            var cause = skipped?.InnerException ?? ex;
            ImportLog.ImportFailedWithException(_logger, cause, jobId, request.TableName);
            errorMessage = UnreadableSourceMessage(cause);
            result = ImportResult.CreateFailure(
                request.TableName,
                format ?? SupportedFileFormat.GeoJson,
                errorMessage,
                stopwatch.Elapsed,
                skipped is null ? warnings : [.. warnings, skipped.SkippedWarning],
                validationErrors: skipped?.SkippedIssues);
            return result;
        }
        catch (Npgsql.PostgresException ex)
        {
            // Keep the full server message (which can include relation/function/schema/
            // constraint names) in the server log, but never relay it to the client. The
            // client-facing message maps the standardized SQLSTATE to a short, friendly
            // explanation and includes the SQL state code so operators can correlate
            // without leaking provider internals.
            ImportLog.ImportFailedWithException(_logger, ex, jobId, request.TableName);
            errorMessage = FormatPostgresFailureMessage(ex, request.TableName);
            result = ImportResult.CreateFailure(
                request.TableName,
                format ?? SupportedFileFormat.GeoJson,
                errorMessage,
                stopwatch.Elapsed,
                warnings,
                errorCode: PostgresFailureCode(ex));
            return result;
        }
        // Intentionally broad: this is the top-level import job handler — any unexpected failure
        // not already covered by a specific catch above must still surface as a Failed
        // ImportResult instead of crashing the request/job, and the message is a generic
        // client-safe fallback so no provider internals leak.
        catch (Exception ex) when (startedLogged && ex is not OutOfMemoryException)
        {
            ImportLog.ImportFailedWithException(_logger, ex, jobId, request.TableName);
            errorMessage = "Import failed.";
            result = ImportResult.CreateFailure(
                request.TableName,
                format ?? SupportedFileFormat.GeoJson,
                errorMessage,
                stopwatch.Elapsed,
                warnings,
                ImportFailureCodes.ServerFault);
            return result;
        }
        finally
        {
            stopwatch.Stop();
            if (fileStream?.CanSeek == true)
            {
                bytesRead = fileStream.Position;
            }

            if (prefixedStream != null)
            {
                await prefixedStream.DisposeAsync();
            }

            if (geoPackageStream != null)
            {
                await geoPackageStream.DisposeAsync();
            }

            if (kmzStream != null)
            {
                await kmzStream.DisposeAsync();
            }

            if (fgbTempStream != null)
            {
                await fgbTempStream.DisposeAsync();
            }

            if (ownedFileStream != null)
            {
                await ownedFileStream.DisposeAsync();
            }

            if (localFileStream != null)
            {
                await localFileStream.DisposeAsync();
            }

            CleanupShapefileScratch(shapefileScratch);
            CleanupGeoPackageScratch(geoPackageScratch);
            CleanupKmzScratch(kmzScratch);
            CleanupFileGdbScratch(fileGdbScratch);
            CleanupGeoParquetScratch(geoParquetScratch);
            if (startedLogged)
            {
                RecordImportOutcome(new ImportOutcome
                {
                    JobId = jobId,
                    TableName = request.TableName,
                    FormatName = formatName,
                    Mode = mode,
                    Status = status,
                    ErrorMessage = errorMessage,
                    Elapsed = stopwatch.Elapsed,
                    BytesRead = bytesRead,
                    ImportedCount = importedCount,
                    FailedCount = failedCount
                });
            }
        }
    }

    private static string FormatPostgresFailureMessage(Npgsql.PostgresException ex, string tableName) =>
        ImportTargetDependencies.IsFailure(ex)
            ? ImportTargetDependencies.Message
            : ex.SqlState == "HN409"
            ? $"IMPORT_TARGET_NOT_OWNED: Import target '{tableName}' or its staging table is not owned by the importer; it was not modified. Choose a new target or ask the database administrator to adopt a verified legacy import."
            : $"Import failed: {DescribePostgresError(ex.SqlState)} (SQL state {ex.SqlState}).";

    private FileStream OpenSequentialReadStream(string path) =>
        new(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            BufferSize = _limits.StreamBufferSize,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });

    private void RecordImportOutcome(ImportOutcome outcome)
    {
        RecordImportMetrics(
            outcome.FormatName, outcome.Mode, outcome.Status, outcome.Elapsed,
            outcome.BytesRead, outcome.ImportedCount, outcome.FailedCount);

        if (outcome.Status == "success")
        {
            ImportLog.ImportCompleted(_logger, outcome.JobId, outcome.TableName, outcome.FormatName, outcome.Mode,
                outcome.ImportedCount, outcome.FailedCount, outcome.Elapsed.TotalMilliseconds, outcome.BytesRead);
        }
        else if (outcome.Status == "cancelled")
        {
            ImportLog.ImportCancelled(_logger, outcome.JobId, outcome.TableName, outcome.FormatName, outcome.Mode,
                outcome.ImportedCount, outcome.FailedCount, outcome.Elapsed.TotalMilliseconds, outcome.BytesRead);
        }
        else
        {
            ImportLog.ImportFailed(_logger, outcome.JobId, outcome.TableName, outcome.FormatName, outcome.Mode,
                outcome.ImportedCount, outcome.FailedCount, outcome.ErrorMessage ?? "Unknown error",
                outcome.Elapsed.TotalMilliseconds, outcome.BytesRead);
        }
    }

    private readonly record struct ImportOutcome
    {
        public required string JobId { get; init; }
        public required string TableName { get; init; }
        public required string FormatName { get; init; }
        public required string Mode { get; init; }
        public required string Status { get; init; }
        public string? ErrorMessage { get; init; }
        public required TimeSpan Elapsed { get; init; }
        public long? BytesRead { get; init; }
        public required int ImportedCount { get; init; }
        public required int FailedCount { get; init; }
    }

    private static string DescribePostgresError(string? sqlState) => sqlState switch
    {
        "42P01" => "a required staging table was not available",
        "42883" => "a required database function was not available",
        "23505" => "a record with a conflicting key already exists",
        "23502" => "a required value was missing",
        "23503" => "a referenced record was missing",
        "22P02" or "22P04" or "22023" => "the data could not be parsed for the target columns",
        "2200H" => "the table's feature id sequence reached its limit of 2147483647; replace the table or import into a new one",
        _ => "an unexpected database error occurred",
    };

    private static string SanitizeImportValidationMessage(Exception exception)
    {
        var message = string.IsNullOrWhiteSpace(exception.Message)
            ? "Import file is invalid."
            : exception.Message;

        message = ImportErrorUrlRegex().Replace(message, "[redacted-url]");
        message = ImportErrorAbsolutePathRegex().Replace(message, "[redacted-path]");
        return message.Length <= 512 ? message : string.Concat(message.AsSpan(0, 512), "...");
    }

    [GeneratedRegex(@"https?://[^\s""'<>)]*", RegexOptions.IgnoreCase)]
    private static partial Regex ImportErrorUrlRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:[A-Za-z]:\\|/)[^\s""'<>)]*", RegexOptions.IgnoreCase)]
    private static partial Regex ImportErrorAbsolutePathRegex();
}

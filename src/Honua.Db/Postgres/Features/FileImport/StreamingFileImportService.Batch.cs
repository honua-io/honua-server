// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.Infrastructure.Crs;
using System.Diagnostics;
using System.Text.Json;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries.Utilities;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using Npgsql;
using NpgsqlTypes;
using Honua.Core.Configuration;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Reports;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Geometry.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private sealed record ImportBatchRequest
    {
        public required string SchemaName { get; init; }
        public required string TableName { get; init; }
        public required List<IFeature> Features { get; init; }
        public int SourceSrid { get; init; }
        public int TargetSrid { get; init; }
        public required GeometryWkbWriter WkbWriter { get; init; }
        public ImportLoadMode LoadMode { get; init; }
        public required IReadOnlyList<string> KeyColumns { get; init; }
        public required GeometryRepairTally RepairTally { get; init; }
        public DirectImportGuard? DirectGuard { get; init; }
        public long FirstFeature { get; init; } = 1;
        public DatumTransformationSelection? RequestedDatumSelection { get; init; }
        public ImportReportRecorder? RowRecorder { get; init; }
        public List<int> SourceRows { get; init; } = [];

        // Shared by every batch of one import, so widenings made batch by batch reach the import result.
        public List<string> FitWarnings { get; init; } = [];
    }

    private sealed record ImportBatchWriteRequest
    {
        public NpgsqlTransaction? Transaction { get; init; }
        public required string SchemaName { get; init; }
        public required string TableName { get; init; }
        public required List<IFeature> Features { get; init; }
        public required Lazy<WkbGateResult>[] GeometryResults { get; init; }
        public int SourceSrid { get; init; }
        public int TargetSrid { get; init; }
        public ImportLoadMode LoadMode { get; init; }
        public required IReadOnlyList<string> KeyColumns { get; init; }
        public string? DatumPipeline { get; init; }
        public ImportReportRecorder? RowRecorder { get; init; }
        public List<int> SourceRows { get; init; } = [];
        public HashSet<int> UnwrittenRows { get; } = [];
    }

    private string? ResolveBatchDatumPipeline(ImportBatchRequest batch)
    {
        if (batch.RequestedDatumSelection is not null && batch.Features.Any(feature =>
                feature.Geometry is { SRID: > 0 } geometry && geometry.SRID != batch.SourceSrid))
        {
            throw new InvalidOperationException("An explicit datum transformation requires every geometry to use the request source CRS.");
        }

        return batch.RequestedDatumSelection?.ProjPipeline is { Length: > 0 } pipeline
            ? ProjPipelineInverter.Orient(pipeline, batch.RequestedDatumSelection.TransformForward)
            : ResolveImportDatumPipeline(batch.SourceSrid, batch.TargetSrid, TryImportEnvelope(batch.Features, batch.SourceSrid));
    }

    private async Task<(int imported, int failed)> InsertBatchAsync(
        NpgsqlConnection connection,
        ImportBatchRequest batch,
        CancellationToken cancellationToken)
    {
        var datumPipeline = ResolveBatchDatumPipeline(batch);

        var imported = 0;
        var failed = 0;

        using var activity = _activitySource.StartActivity("Import.InsertBatch");
        activity?.SetTag("import.table", batch.TableName);
        activity?.SetTag("import.feature_count", batch.Features.Count);
        activity?.SetTag("import.load_mode", batch.LoadMode.ToString());

        // Direct writes always protect epoch/identity validation and rows in one batch transaction.
        // Existing staging commit boundaries remain unchanged; savepoints isolate row fallback.
        var useTransaction = batch.DirectGuard is not null || (_limits.UseTransactions && !_limits.ContinueOnError);
        await using var transaction = useTransaction
            ? await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            : null;

        var tallyBefore = batch.RepairTally.Copy();
        // Lazy caches failures as well as WKB: SQL fast-path rollback must not repeat repair,
        // cutter mutations or tally increments when retrying the same bounded batch row.
        var geometryResults = batch.Features.Select(feature => new Lazy<WkbGateResult>(
            () => CreateWkb(feature, batch.WkbWriter, batch.RepairTally, batch.TargetSrid))).ToArray();
        var writeBatch = new ImportBatchWriteRequest
        {
            Transaction = transaction,
            SchemaName = batch.SchemaName,
            TableName = batch.TableName,
            Features = batch.Features,
            GeometryResults = geometryResults,
            SourceSrid = batch.SourceSrid,
            TargetSrid = batch.TargetSrid,
            LoadMode = batch.LoadMode,
            KeyColumns = batch.KeyColumns,
            DatumPipeline = datumPipeline,
            RowRecorder = batch.RowRecorder,
            SourceRows = batch.SourceRows
        };
        var useSavepoints = transaction is not null && _limits.ContinueOnError;
        try
        {
            var previousType = batch.DirectGuard is null
                ? null
                : await PrepareDirectWriteAsync(transaction!, batch with { Features = GateSurvivors(batch.Features, geometryResults) }, cancellationToken);
            if (useSavepoints)
            {
                await transaction!.SaveAsync("import_batch_fast", cancellationToken);
            }
            try
            {
                imported = await InsertBatchFastAsync(connection, writeBatch, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (_limits.ContinueOnError && IsRowLevelWriteFailure(ex))
            {
                if (useSavepoints)
                {
                    await transaction!.RollbackAsync("import_batch_fast", CancellationToken.None);
                    await transaction.ReleaseAsync("import_batch_fast", CancellationToken.None);
                }
                (imported, failed) = await InsertBatchIndividuallyAsync(connection, writeBatch, cancellationToken);
            }

            if (previousType is not null)
            {
                await RefreshImportedGeometryTypeAsync(
                    connection, batch.SchemaName, batch.TableName, cancellationToken, transaction, previousType);
            }
            if (transaction != null)
            {
                await transaction.CommitSafelyAsync(cancellationToken);
            }
            if (batch.DirectGuard is not null)
            {
                batch.RowRecorder?.RecordRowsKept(imported);
            }
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            if (transaction != null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                batch.RepairTally.Restore(tallyBefore);
            }
            throw;
        }

        await RecordGateOutcomesAsync(writeBatch, cancellationToken);
        activity?.SetTag("import.imported_count", imported);
        activity?.SetTag("import.failed_count", failed);

        return (imported, failed);
    }

    private static async Task<int> InsertBatchFastAsync(
        NpgsqlConnection connection,
        ImportBatchWriteRequest batch,
        CancellationToken cancellationToken)
    {
        var wkbs = new List<byte[]?>(batch.Features.Count);
        var sourceSrids = new List<int>(batch.Features.Count);
        var properties = new List<string>(batch.Features.Count);

        for (var i = 0; i < batch.Features.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var feature = batch.Features[i];
            var gate = batch.GeometryResults[i].Value;

            // A gate skip must exclude the whole row, not degrade it: a null WKB is a legal
            // null-geometry row, so passing the skipped feature through would silently import
            // its properties without geometry instead of skipping the feature.
            if (gate.Skipped)
            {
                continue;
            }

            wkbs.Add(gate.Wkb);

            // Use per-feature SRID when available (e.g. multi-layer FileGDBs
            // where each layer may have its own CRS).
            var featureSrid = feature.Geometry?.SRID;
            sourceSrids.Add(featureSrid is > 0 ? featureSrid.Value : batch.SourceSrid);
            properties.Add(BuildPropertiesJson(feature));
        }

        if (wkbs.Count == 0)
        {
            // Every feature in the batch was skipped by the geometry gate.
            return 0;
        }

        // Keyed upsert routes the whole batch through a single unnest-driven
        // INSERT ... ON CONFLICT DO UPDATE (honua.bulk_upsert_import_features) so colliding
        // rows merge in place without dropping the target. It honors the same datum pipeline
        // CASE as the insert path via the optional datum_source_srid/datum_pipeline params.
        if (batch.LoadMode == ImportLoadMode.Upsert)
        {
            return await UpsertBatchFastAsync(
                connection,
                batch.Transaction,
                batch.SchemaName,
                batch.TableName,
                wkbs,
                sourceSrids,
                properties,
                batch.SourceSrid,
                batch.TargetSrid,
                batch.DatumPipeline,
                batch.KeyColumns,
                cancellationToken);
        }

        var sql = batch.DatumPipeline is null
            ? """
                SELECT honua.insert_import_feature(
                    @schema_name,
                    @table_name,
                    payload.wkb,
                    payload.source_srid,
                    @target_srid,
                    payload.properties)
                FROM unnest(@wkbs, @source_srids, @properties) AS payload(wkb, source_srid, properties)
                """
            : """
                SELECT honua.insert_import_feature(
                    @schema_name,
                    @table_name,
                    payload.wkb,
                    payload.source_srid,
                    @target_srid,
                    payload.properties,
                    CASE WHEN payload.source_srid = @datum_source_srid THEN @datum_pipeline ELSE NULL END)
                FROM unnest(@wkbs, @source_srids, @properties) AS payload(wkb, source_srid, properties)
                """;

        await using var command = new NpgsqlCommand(sql, connection)
        {
            Transaction = batch.Transaction
        };
        command.Parameters.Add("schema_name", NpgsqlDbType.Text).Value = batch.SchemaName;
        command.Parameters.Add("table_name", NpgsqlDbType.Text).Value = batch.TableName;
        command.Parameters.Add("target_srid", NpgsqlDbType.Integer).Value = batch.TargetSrid;
        command.Parameters.Add("wkbs", NpgsqlDbType.Array | NpgsqlDbType.Bytea).Value = wkbs;
        command.Parameters.Add("source_srids", NpgsqlDbType.Array | NpgsqlDbType.Integer).Value = sourceSrids;
        command.Parameters.Add("properties", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value = properties;
        if (batch.DatumPipeline is not null)
        {
            command.Parameters.Add("datum_source_srid", NpgsqlDbType.Integer).Value = batch.SourceSrid;
            command.Parameters.Add("datum_pipeline", NpgsqlDbType.Text).Value = batch.DatumPipeline;
        }

        var imported = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            imported++;
        }

        return imported;
    }

    private static async Task<int> UpsertBatchFastAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string schemaName,
        string tableName,
        List<byte[]?> wkbs,
        List<int> sourceSrids,
        List<string> properties,
        int sourceSrid,
        int targetSrid,
        string? datumPipeline,
        IReadOnlyList<string> keyColumns,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(BulkUpsertImportFeaturesSql, connection)
        {
            Transaction = transaction
        };
        command.Parameters.Add("schema_name", NpgsqlDbType.Text).Value = schemaName;
        command.Parameters.Add("table_name", NpgsqlDbType.Text).Value = tableName;
        command.Parameters.Add("target_srid", NpgsqlDbType.Integer).Value = targetSrid;
        command.Parameters.Add("wkbs", NpgsqlDbType.Array | NpgsqlDbType.Bytea).Value = wkbs;
        command.Parameters.Add("source_srids", NpgsqlDbType.Array | NpgsqlDbType.Integer).Value = sourceSrids;
        command.Parameters.Add("properties", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value = properties;
        command.Parameters.Add("key_columns", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = keyColumns.ToArray();
        command.Parameters.Add("datum_source_srid", NpgsqlDbType.Integer).Value =
            datumPipeline is null ? DBNull.Value : sourceSrid;
        command.Parameters.Add("datum_pipeline", NpgsqlDbType.Text).Value =
            datumPipeline ?? (object)DBNull.Value;

        var processed = await command.ExecuteScalarAsync(cancellationToken);
        return processed is int count ? count : wkbs.Count;
    }

    private async Task<(int imported, int failed)> InsertBatchIndividuallyAsync(
        NpgsqlConnection connection,
        ImportBatchWriteRequest batch,
        CancellationToken cancellationToken)
    {
        var imported = 0;
        var failed = 0;
        var isUpsert = batch.LoadMode == ImportLoadMode.Upsert;

        var commandText = isUpsert
            ? UpsertImportFeatureSql
            : (batch.DatumPipeline is null ? InsertImportFeatureSql : InsertImportFeatureWithDatumSql);

        await using var command = new NpgsqlCommand(commandText, connection)
        {
            Transaction = batch.Transaction
        };
        command.Parameters.Add("schema_name", NpgsqlDbType.Text).Value = batch.SchemaName;
        command.Parameters.Add("table_name", NpgsqlDbType.Text).Value = batch.TableName;
        var wkbParameter = command.Parameters.Add("wkb", NpgsqlDbType.Bytea);
        var sourceSridParameter = command.Parameters.Add("source_srid", NpgsqlDbType.Integer);
        sourceSridParameter.Value = batch.SourceSrid;
        command.Parameters.Add("target_srid", NpgsqlDbType.Integer).Value = batch.TargetSrid;
        var propertiesParameter = command.Parameters.Add("properties", NpgsqlDbType.Jsonb);
        if (isUpsert)
        {
            command.Parameters.Add("key_columns", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = batch.KeyColumns.ToArray();
        }
        var datumPipelineParameter = batch.DatumPipeline is null || isUpsert
            ? null
            : command.Parameters.Add("datum_pipeline", NpgsqlDbType.Text);

        var useSavepoints = batch.Transaction is not null && _limits.ContinueOnError;
        for (var row = 0; row < batch.Features.Count; row++)
        {
            var feature = batch.Features[row];
            cancellationToken.ThrowIfCancellationRequested();
            if (useSavepoints)
            {
                await batch.Transaction!.SaveAsync("import_row", cancellationToken);
            }
            try
            {
                var gate = batch.GeometryResults[row].Value;

                // A gate skip excludes the whole row (see InsertBatchFastAsync): inserting the
                // feature with a NULL wkb would import its properties as a null-geometry row.
                if (gate.Skipped)
                {
                    if (useSavepoints)
                    {
                        await batch.Transaction!.ReleaseAsync("import_row", cancellationToken);
                    }
                    continue;
                }

                wkbParameter.Value = gate.Wkb ?? (object)DBNull.Value;
                var featureSrid = feature.Geometry?.SRID;
                var effectiveSourceSrid = featureSrid is > 0 ? featureSrid.Value : batch.SourceSrid;
                sourceSridParameter.Value = effectiveSourceSrid;
                if (datumPipelineParameter is not null)
                {
                    datumPipelineParameter.Value = effectiveSourceSrid == batch.SourceSrid
                        ? batch.DatumPipeline!
                        : (object)DBNull.Value;
                }
                propertiesParameter.Value = BuildPropertiesJson(feature);
                if (isUpsert && batch.DatumPipeline is not null)
                {
                    await UpsertBatchFastAsync(connection, batch.Transaction, batch.SchemaName, batch.TableName,
                        new List<byte[]?> { gate.Wkb }, new List<int> { effectiveSourceSrid },
                        new List<string> { BuildPropertiesJson(feature) }, batch.SourceSrid, batch.TargetSrid,
                        batch.DatumPipeline, batch.KeyColumns, cancellationToken);
                }
                else
                {
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                imported++;
                if (useSavepoints)
                {
                    await batch.Transaction!.ReleaseAsync("import_row", cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && (!_limits.ContinueOnError || IsRowLevelWriteFailure(ex)))
            {
                if (useSavepoints)
                {
                    await batch.Transaction!.RollbackAsync("import_row", CancellationToken.None);
                    await batch.Transaction.ReleaseAsync("import_row", CancellationToken.None);
                }
                ImportLog.FeatureInsertFailed(_logger, ex, batch.TableName);
                failed++;
                await RecordWriteFailureAsync(batch, row, ex);
                if (!_limits.ContinueOnError)
                {
                    throw;
                }
            }
        }

        return (imported, failed);
    }

    internal static bool IsRowLevelWriteFailure(Exception exception)
        => exception switch
        {
            PostgresException pg => pg.SqlState.StartsWith("22", StringComparison.Ordinal)
                || pg.SqlState.StartsWith("23", StringComparison.Ordinal)
                || pg.SqlState == PostgresErrorCodes.InternalError,
            InvalidDataException or FormatException => true,
            _ => false,
        };

    // Rows the geometry gate skips are never written, so the checks against the live table ignore them.
    private static List<IFeature> GateSurvivors(List<IFeature> features, Lazy<WkbGateResult>[] geometryResults)
        => [.. features.Where((_, index) => !geometryResults[index].Value.Skipped)];

    private static string BuildPropertiesJson(IFeature feature)
    {
        if (feature.Attributes is null)
        {
            return "{}";
        }

        var names = feature.Attributes.GetNames();
        if (names.Length == 0)
        {
            return "{}";
        }

        var values = feature.Attributes.GetValues();
        var properties = new Dictionary<string, object?>(names.Length, StringComparer.Ordinal);
        for (var i = 0; i < names.Length; i++)
        {
            properties[names[i]] = values[i];
        }

        return JsonSerializer.Serialize(properties, ImportJsonContext.Default.DictionaryStringObject);
    }

    private WkbGateResult CreateWkb(
        IFeature feature,
        GeometryWkbWriter wkbWriter,
        GeometryRepairTally repairTally,
        int targetSrid)
    {
        if (feature.Geometry == null)
        {
            return new WkbGateResult(null, null);
        }

        var geometry = feature.Geometry;
        GateIssue? repairIssue = null;

        // Hard memory guard: reject oversized geometries on vertex/ring count BEFORE
        // materializing coordinate arrays or writing WKB. A single island-scale multipolygon can
        // carry millions of vertices; copying its coordinates and serializing its WKB can allocate
        // hundreds of MB and OOM-crash a memory-constrained serverless host. This guard runs
        // regardless of the optional ValidateGeometry pass so the ceiling always holds, and surfaces
        // a clear, machine-readable error (413-style) rather than crashing.
        var sizeResult = ImportGeometrySizeGuard.Check(geometry, _limits.MaxVertices, _limits.MaxRings);
        if (!sizeResult.IsWithinLimits)
        {
            return SkipTooLarge(repairTally, sizeResult.Message ?? "Geometry exceeds import size limit.");
        }

        // Mixed vertex dimensions would store NaN elevations, so they are refused even when the
        // optional validation pass is off.
        var validationError = VertexDimensions.MixesZ(geometry) ? VertexDimensions.MixedZMessage
            : _limits.ValidateGeometry ? ValidateGeometry(geometry)
            : null;
        if (validationError != null)
        {
            if (_limits.SkipInvalidGeometry)
            {
                return WkbGateResult.Skip(repairTally, GateIssue.Rejected(ImportRowCategories.InvalidGeometry, validationError));
            }

            throw new InvalidOperationException($"Geometry validation failed: {validationError}");
        }

        // Shared topology validity gate (Accept/Strict/Repair). Repair uses the NetTopologySuite
        // GeometryFixer, the managed form of the structure rule every bulk door applies (PostGIS
        // ST_MakeValid with method=structure for migrations and managed copies): each ring is fixed
        // on its own and holes are cut from the area they lie in, so no area is gained. Edits are
        // never repaired; they are refused. Fixing here prevents a self-intersecting polygon from
        // being stored to later blow up overlay queries with a GEOS TopologyException.
        //
        // Only areal geometry (Polygon/MultiPolygon and nested collections) can be topologically
        // invalid, so points/lines skip both the coordinate walk and the expensive IsValid
        // topology-graph build. Finiteness is required before IsValid: the earlier ValidateGeometry
        // pass already guarantees it when enabled, otherwise walk the coordinates once here. NaN/
        // Infinity ordinates cannot be validated or repaired meaningfully and are left to PostGIS.
        if (_limits.GeometryValidityMode != ValidationMode.Accept
            && geometry.OgcGeometryType is NetTopologySuite.Geometries.OgcGeometryType.Polygon
                or NetTopologySuite.Geometries.OgcGeometryType.MultiPolygon
                or NetTopologySuite.Geometries.OgcGeometryType.GeometryCollection)
        {
            var coordinatesFinite = _limits.ValidateGeometry || ValidateCoordinates(geometry);
            if (coordinatesFinite && !geometry.IsValid)
            {
                if (_limits.GeometryValidityMode == ValidationMode.Strict)
                {
                    if (_limits.SkipInvalidGeometry)
                    {
                        ImportLog.GeometryInvalidSkipped(_logger);
                        return WkbGateResult.Skip(repairTally, GateIssue.Rejected(
                            ImportRowCategories.InvalidGeometry, GateReasons.InvalidTopology));
                    }

                    throw new InvalidOperationException(
                        "Geometry validation failed: geometry topology is invalid (self-intersection, ring orientation, or hole placement).");
                }

                // ValidationMode.Repair
                if (ImportGeometryRepair.LimitReason(geometry) is { } tooComplex)
                {
                    return SkipTooLarge(repairTally, tooComplex);
                }

                NtsGeometry? repaired;
                try
                {
                    repaired = GeometryFixer.Fix(geometry);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (_limits.SkipInvalidGeometry)
                    {
                        ImportLog.GeometryRepairFailedSkipped(_logger, ex);
                        return WkbGateResult.Skip(repairTally, Unrepairable);
                    }

                    throw new InvalidOperationException("Geometry repair failed.", ex);
                }

                if (repaired == null || repaired.IsEmpty)
                {
                    if (_limits.SkipInvalidGeometry)
                    {
                        ImportLog.GeometryRepairEmptySkipped(_logger);
                        return WkbGateResult.Skip(repairTally, Unrepairable);
                    }

                    throw new InvalidOperationException("Geometry repair produced an empty geometry.");
                }

                // Re-validate the repaired geometry: for pathological input GeometryFixer can return
                // a result that is still invalid. Treat that like the Strict/skip branch rather than
                // counting it as a successful repair and storing a still-broken geometry.
                if (!repaired.IsValid)
                {
                    if (_limits.SkipInvalidGeometry)
                    {
                        ImportLog.GeometryInvalidSkipped(_logger);
                        return WkbGateResult.Skip(repairTally, Unrepairable);
                    }

                    throw new InvalidOperationException(
                        "Geometry repair did not produce a valid geometry.");
                }

                repaired.SRID = geometry.SRID;

                // Make-valid can add vertices and rings, so the size guard runs again before the repair counts.
                if (OverSizeLimit(repaired, repairTally, "Repaired") is { } repairedTooLarge)
                {
                    return repairedTooLarge;
                }

                geometry = repaired;
                repairTally.Repaired++;
                repairIssue = GateIssue.Repaired;
            }
        }

        if (FitToTargetRange(geometry, repairTally, ImportTargetRange.For(feature, targetSrid)) is not { } inRange)
        {
            return new WkbGateResult(null, OutsideTargetRange);
        }

        // Fitting can split a shape at the antimeridian and add clipping vertices, so the size guard runs again.
        if (!ReferenceEquals(inRange, geometry) && OverSizeLimit(inRange, repairTally, "Fitted") is { } fittedTooLarge)
        {
            return fittedTooLarge;
        }

        geometry = inRange;
        var sourceGeometry = feature as IImportGeometrySource;
        var stored = geometry;
        if (sourceGeometry?.HasPlanarEdges != true)
        {
            try
            {
                stored = AntimeridianCutter.CutStoredGeometry(geometry, targetSrid);
            }
            catch (NetTopologySuite.Geometries.TopologyException)
            {
                stored = geometry;
            }
        }
        if (!ReferenceEquals(stored, geometry))
        {
            // A Web Mercator ring cut into the geographic target carries that target SRID,
            // so the insert does not ST_Transform the already-cut ordinates a second time.
            feature.Geometry = stored;
            geometry = stored;
            if (OverSizeLimit(geometry, repairTally, "Cut") is { } cutTooLarge)
            {
                return cutTooLarge;
            }
        }

        var writer = SelectWkbWriter(geometry, wkbWriter, sourceGeometry);
        var wkb = writer.Write(geometry);

        if (wkb.Length > _limits.MaxWkbSize)
        {
            // The serialized WKB exceeded the per-geometry byte ceiling. This is also enforced
            // independently of ValidateGeometry so a degenerate geometry (few vertices, huge
            // serialized size) cannot blow the memory budget.
            if (_limits.SkipInvalidGeometry)
            {
                ImportLog.GeometryTooLargeSkipped(
                    _logger,
                    $"Geometry WKB size ({wkb.Length:N0} bytes) exceeds maximum allowed ({_limits.MaxWkbSize:N0} bytes).");
                return WkbGateResult.Skip(repairTally, TooLarge(null));
            }

            throw new ImportGeometryTooLargeException(
                $"Geometry WKB size ({wkb.Length:N0} bytes) exceeds maximum allowed ({_limits.MaxWkbSize:N0} bytes). "
                + "Explode multipart features or simplify the geometry before importing.");
        }

        if (feature is RepairedSourceGeometryFeature)
        {
            repairTally.Repaired++;
            repairIssue = GateIssue.Repaired;
        }

        return new WkbGateResult(wkb, repairIssue);
    }

    // A skip when a geometry derived from the source breaks the vertex or ring limit and rows may be skipped; throws otherwise.
    private WkbGateResult? OverSizeLimit(
        NetTopologySuite.Geometries.Geometry geometry,
        GeometryRepairTally repairTally,
        string derivedBy)
    {
        var sizeResult = ImportGeometrySizeGuard.Check(geometry, _limits.MaxVertices, _limits.MaxRings);
        if (sizeResult.IsWithinLimits)
        {
            return null;
        }

        return SkipTooLarge(repairTally, sizeResult.Message ?? $"{derivedBy} geometry exceeds import size limit.");
    }

    private WkbGateResult SkipTooLarge(GeometryRepairTally repairTally, string message)
    {
        if (!_limits.SkipInvalidGeometry)
        {
            throw new ImportGeometryTooLargeException(message);
        }

        ImportLog.GeometryTooLargeSkipped(_logger, message);
        return WkbGateResult.Skip(repairTally, TooLarge(message));
    }

    // The geometry fitted to the target projection's range; null when nothing of it can be represented and the row is skipped.
    private NetTopologySuite.Geometries.Geometry? FitToTargetRange(
        NetTopologySuite.Geometries.Geometry geometry,
        GeometryRepairTally repairTally,
        ImportTargetRange targetRange)
    {
        if (repairTally.FitToTargetRange(geometry, targetRange) is { } inRange)
        {
            return inRange;
        }

        if (!_limits.SkipInvalidGeometry)
        {
            throw new InvalidOperationException("Geometry lies entirely outside the target projection's range.");
        }

        repairTally.CountOutsideTargetRange();
        return null;
    }

    private static GeometryWkbWriter SelectWkbWriter(
        NetTopologySuite.Geometries.Geometry geometry,
        GeometryWkbWriter plainWriter,
        IImportGeometrySource? sourceGeometry)
    {
        var (hasZ, hasM) = DetectZm(geometry);
        hasZ |= sourceGeometry?.HasDeclaredZ == true;
        hasM |= sourceGeometry?.HasDeclaredM == true;
        if (!hasZ && !hasM)
        {
            return plainWriter;
        }

        return new GeometryWkbWriter { WritesZ = hasZ, WritesM = hasM };
    }

    private static readonly GateIssue Unrepairable = GateIssue.Rejected(ImportRowCategories.InvalidGeometry, GateReasons.Unrepairable);

    private static readonly GateIssue OutsideTargetRange = GateIssue.Rejected(ImportRowCategories.CoordinateOutOfRange, GateReasons.OutsideTargetRange);

    private static GateIssue TooLarge(string? sizeMessage)
        => GateIssue.Rejected(ImportRowCategories.GeometryTooLarge, sizeMessage ?? GateReasons.TooLarge);

    private readonly record struct WkbGateResult(byte[]? Wkb, GateIssue? Issue)
    {
        public bool Skipped => Issue?.Action == ImportRowActions.Rejected;

        public static WkbGateResult Skip(GeometryRepairTally repairTally, GateIssue issue)
        {
            repairTally.SkippedInvalid++;
            return new WkbGateResult(null, issue);
        }
    }
}

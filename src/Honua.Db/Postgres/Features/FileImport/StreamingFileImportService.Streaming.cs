// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Runtime.CompilerServices;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using NetTopologySuite.Features;
using Npgsql;
using FileGdb = Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private sealed record StreamingImportPlan(ImportRequest Request, Stream FileStream, SupportedFileFormat Format)
    {
        public required int SourceSrid { get; init; }

        public required string[] Warnings { get; init; }

        public IProgress<ImportProgress>? Progress { get; init; }

        public required string JobId { get; init; }

        public ShapefileScratch? ShapefileScratch { get; init; }

        public FileGdbScratch? FileGdbScratch { get; init; }

        public double? CoordinateEpoch { get; init; }

        public bool ChecksUndeclaredCrsInPass { get; init; }
    }

    private async Task<(int imported, int failed, int repaired, string[] warnings, IReadOnlyList<ImportValidationIssue> rowIssues, string physicalTableName, bool replacementBlocked, IReadOnlyList<ImportTypedColumn> typedColumns, int storedSrid, ImportTargetChange? targetChange, string? keyField)> ImportStreamingAsync(
        StreamingImportPlan plan,
        CancellationToken cancellationToken)
    {
        var (request, fileStream, format) = (plan.Request, plan.FileStream, plan.Format);
        var (sourceSrid, warnings, progress, jobId) = (plan.SourceSrid, plan.Warnings, plan.Progress, plan.JobId);
        var (shapefileScratch, fileGdbScratch, coordinateEpoch) = (plan.ShapefileScratch, plan.FileGdbScratch, plan.CoordinateEpoch);
        await using var lease = await OpenConnectionAsync(cancellationToken);
        // The whole import holds the replace session lock below. On Lambda it runs on an unpooled
        // connection, so closing it ends the RDS Proxy-pinned session.
        await using var session = await _sessionLockConnections
            .OpenAsync(lease, cancellationToken, hasCallerTransaction: lease.Transaction is not null)
            .ConfigureAwait(false);
        var connection = session.Connection;

        // Validate and prepare table
        var targetSchema = ResolveTargetSchema(request.TargetSchema);
        var allowedTableName = await ResolvePhysicalTableNameAsync(
            connection, targetSchema, request.TableName, cancellationToken);
        var loadMode = request.LoadMode;

        // Every load mode shares one staging name per logical target. Hold the replace
        // advisory lock for append and upsert too, so a concurrent replace cannot drop
        // an in-flight append's staging table or its live rows.
        ImportedDatasetSpatialMetadata.SessionLock? replaceLock = null;
        var dataCommitted = false;
        var appendUsesStaging = false;
        CreatedTarget? createdTarget = null;
        try
        {
            replaceLock = await ImportedDatasetSpatialMetadata.AcquireImportSessionLockAsync(
                connection,
                (targetSchema, allowedTableName),
                cancellationToken);

            var target = await PrepareImportTargetAsync(
                connection, new ImportTargetOptions
                {
                    Request = request,
                    Schema = targetSchema,
                    Table = allowedTableName,
                    SourceSrid = sourceSrid,
                    CoordinateEpoch = coordinateEpoch
                },
                cancellationToken);
            request = request with { TargetSrid = target.StorageSrid, KeyColumns = target.KeyField is { } key ? [.. key.Names] : [] };
            var requestedDatumSelection = target.RequestedDatumSelection;
            var loadTableName = target.LoadTableName;
            var hadExistingTarget = target.HadExistingTarget;
            createdTarget = CreatedTargetOf(target, loadMode, (targetSchema, allowedTableName));
            appendUsesStaging = target.AppendUsesStaging;
            var directGuard = loadMode.SwapsInWholeTable() || appendUsesStaging
                ? null
                : new DirectImportGuard(target.LiveIdentity!.Value, coordinateEpoch);
            var directBatchAttempted = false;
            var directFitWarnings = new List<string>();
            (warnings, var undeclaredScan, var checksMixedSourceCrsInPass) = directGuard is not null && hadExistingTarget
                ? (await PrepareDirectTargetCrsAsync(plan, cancellationToken), null, false)
                : CreateSinglePassCrsState(plan);

            // A Replace load streams into a <table>__staging sibling (loadTableName) rather than
            // the live table. Before this try, the only path that ever reclaimed that sibling on
            // failure was the NEXT replace's CreateStagingTableAsync (DROP TABLE IF EXISTS ...
            // CREATE TABLE), so a thrown exception or a cancellation anywhere below left it and
            // its indexes behind indefinitely. DROP TABLE IF EXISTS makes the cleanup safe
            // to call even when the failure happened after a successful promotion (nothing left to
            // drop, since SwapStagingTableAsync already renamed it away) or before the staging
            // table was created (nothing ever existed).
            try
            {

                // 2-D default writer. CreateWkb upgrades to an emitZ and/or emitM writer per
                // geometry when the source geometry actually carries Z and/or M ordinates
                // (see SelectWkbWriter / DetectZm), so GPX/KML/3-D GeoJSON altitudes and
                // FileGDB/shapefile XYM/XYZM measures are preserved without forcing
                // every 2-D coordinate through an emitZ/emitM writer (which serializes NaN
                // Z/M ordinates that PostGIS rejects, dropping otherwise-valid rows).
                var wkbWriter = new GeometryWkbWriter();
                var batch = new List<IFeature>(_limits.BatchSize);
                var batchBudget = new HeldFeatureBudget(_limits.MaxMemoryBytes);
                var typedColumnInference = new ImportTypedColumnInference(
                    preserveStringScalars: format != SupportedFileFormat.Csv,
                    inferTemporalStrings: format is SupportedFileFormat.GeoJson or SupportedFileFormat.Csv);
                var totalImported = 0;
                var totalFailed = 0;
                var batchesCommitted = 0;
                var repairTally = new GeometryRepairTally();
                var unreadableFeatures = new UnreadableSourceFeatures(_limits);
                // Collects WKT records that could not be parsed (bad WKT/EWKT, stray header lines, a
                // truncated multi-line tail). Surfaced as a completion warning so the loss is never silent.
                var wktGeometryDiagnostics = format == SupportedFileFormat.Wkt ? new WktGeometryDiagnostics() : null;
                Func<int> skippedRows = () => (wktGeometryDiagnostics?.UnparseableRecords ?? 0) + unreadableFeatures.Count;
                // Collects CSV rows whose mapped geometry column held a value that could not be parsed
                // (e.g. malformed WKT). Surfaced as a completion warning so the loss is never silent.
                var csvGeometryDiagnostics = format == SupportedFileFormat.Csv ? new CsvGeometryDiagnostics() : null;
                var columnNames = new ImportColumnNames(request.KeyColumns);
                var rowScreen = new SourceRowScreen(
                    new(request, format, sourceSrid)
                    {
                        Limits = _limits,
                        SkippedRows = skippedRows,
                        UndeclaredScan = undeclaredScan,
                        UnreadableGeometryColumns = () => csvGeometryDiagnostics?.GeometrySourceColumns.Select(columnNames.PublishedNameOf) ?? [],
                    },
                    typedColumnInference);
                var keyScreen = target.KeyField is { } keyField ? new KeyScreen(new(keyField, format, request) { Limits = _limits, Inference = typedColumnInference }) : null;
                var startTime = DateTimeOffset.UtcNow;
                var sourceRows = 0;
                var batchSourceRows = new List<int>(_limits.BatchSize);

                // Stream features based on format
                if (format == SupportedFileFormat.Shapefile && shapefileScratch == null)
                {
                    throw new InvalidOperationException("Shapefile scratch directory was not prepared.");
                }

                var hiddenSourceWarnings = new Dictionary<string, string>(StringComparer.Ordinal);
                var sourceIds = new SourceIdColumn(csvGeometryDiagnostics, hadExistingTarget && loadMode != ImportLoadMode.Replace
                    ? await ReadIncompatibleSourceIdAliasesAsync(connection, (targetSchema, allowedTableName), cancellationToken)
                    : []);
                if (hadExistingTarget && loadMode != ImportLoadMode.Replace)
                {
                    typedColumnInference.KeepNumberColumns(
                        await ReadNumberColumnsAsync(connection, (targetSchema, allowedTableName), cancellationToken));
                }

                var featureStream = ReadImportFeatures(new FeatureReadContext(fileStream, format, loadMode)
                {
                    Request = request,
                    CsvDiagnostics = csvGeometryDiagnostics,
                    WktDiagnostics = wktGeometryDiagnostics,
                    Shapefile = shapefileScratch,
                    SourceSrid = sourceSrid,
                    FileGdbPath = fileGdbScratch?.GdbPath,
                }, cancellationToken);
                var readable = columnNames.Publish(unreadableFeatures.Readable(featureStream, cancellationToken), cancellationToken);
                var inspected = ObserveSourceCrsPassAsync(readable, new SourceCrsPassCheck(sourceSrid, skippedRows) { ChecksMixedSourceCrs = checksMixedSourceCrsInPass, UndeclaredScan = undeclaredScan }, cancellationToken);
                await foreach (var feature in rowScreen.Screen(inspected, cancellationToken).WithCancellation(cancellationToken))
                {
                    // FileGDB included: the resolved/explicit source SRID must win over whatever the
                    // reader's geometry factory carried. CSV is the exception: an EWKT/EWKB
                    // value already carries its own SRID, and stamping the 4326 default here stored
                    // projected coordinates as degrees. An explicit SourceSrid still wins.
                    if (format is SupportedFileFormat.Csv or SupportedFileFormat.Wkt &&
                        !request.SourceSrid.HasValue && HasConflictingSourceSrid(feature, sourceSrid))
                    {
                        throw new InvalidDataException(MixedSourceCrsMessage);
                    }
                    if (feature.Geometry != null &&
                        ShouldApplyDetectedSourceSrid(format, request.SourceSrid, feature.Geometry.SRID))
                    {
                        feature.Geometry.SRID = sourceSrid;
                    }

                    sourceRows++;
                    sourceIds.Preserve(feature, rowScreen.ReleasedRow, typedColumnInference);
                    if (keyScreen is not null && !await keyScreen.PassesAsync(feature, rowScreen.ReleasedRow, cancellationToken))
                    {
                        continue;
                    }
                    batchSourceRows.Add(rowScreen.ReleasedRow);
                    ObserveHiddenSourceProperties(feature, hiddenSourceWarnings);
                    batch.Add(feature);
                    batchBudget.Add(feature);
                    ObserveTypedColumns(typedColumnInference, feature, batchSourceRows[^1]);

                    // Process batch when full
                    if (batch.Count >= _limits.BatchSize || batchBudget.IsSpent)
                    {
                        directBatchAttempted |= directGuard is not null;
                        var (imported, failed) = await InsertBatchAsync(connection, new ImportBatchRequest
                        {
                            JobId = jobId,
                            SchemaName = targetSchema,
                            TableName = loadTableName,
                            Features = batch,
                            SourceSrid = sourceSrid,
                            TargetSrid = request.TargetSrid!.Value,
                            WkbWriter = wkbWriter,
                            LoadMode = loadMode,
                            KeyColumns = request.KeyColumns,
                            RepairTally = repairTally,
                            DirectGuard = directGuard,
                            FirstFeature = totalImported + totalFailed + 1,
                            RequestedDatumSelection = requestedDatumSelection,
                            RowRecorder = request.RowRecorder,
                            SourceRows = batchSourceRows,
                            FitWarnings = directFitWarnings
                        }, cancellationToken);

                        totalImported += imported;
                        totalFailed += failed;
                        batchesCommitted++;
                        batch.Clear();
                        batchBudget.Reset();
                        batchSourceRows.Clear();

                        // Report progress
                        progress?.Report(new ImportProgress
                        {
                            JobId = jobId,
                            Status = ImportStatus.Processing,
                            FeaturesProcessed = totalImported,
                            FailedFeatures = totalFailed + repairTally.Failed +
                                (wktGeometryDiagnostics?.UnparseableRecords ?? 0),
                            RepairedFeatures = repairTally.Repaired,
                            BatchesCommitted = batchesCommitted,
                            TableName = request.TableName,
                            FileName = request.FileName,
                            SourceKind = request.SourceKind,
                            SourceUrl = request.SourceUrl,
                            CloudFileId = request.CloudFileId,
                            UploadId = request.UploadId,
                            Format = format,
                            StartedAt = startTime,
                            BytesRead = fileStream.CanSeek ? fileStream.Position : 0,
                            TotalBytes = fileStream.CanSeek ? fileStream.Length : null,
                            Warnings = warnings,
                            CurrentPhase = "Importing features"
                        });

                        // Yield control to prevent blocking
                        await Task.Yield();
                    }
                }

                // Process remaining features
                if (batch.Count > 0)
                {
                    directBatchAttempted |= directGuard is not null;
                    var (imported, failed) = await InsertBatchAsync(connection, new ImportBatchRequest
                    {
                        JobId = jobId,
                        SchemaName = targetSchema,
                        TableName = loadTableName,
                        Features = batch,
                        SourceSrid = sourceSrid,
                        TargetSrid = request.TargetSrid!.Value,
                        WkbWriter = wkbWriter,
                        LoadMode = loadMode,
                        KeyColumns = request.KeyColumns,
                        RepairTally = repairTally,
                        DirectGuard = directGuard,
                        FirstFeature = totalImported + totalFailed + 1,
                        RequestedDatumSelection = requestedDatumSelection,
                        RowRecorder = request.RowRecorder,
                        SourceRows = batchSourceRows,
                        FitWarnings = directFitWarnings
                    }, cancellationToken);

                    totalImported += imported;
                    totalFailed += failed;
                    batchesCommitted++;
                }

                // Roll geometry-gate skips into the failure tally before the replace path decides
                // whether to promote: a skip excludes the feature entirely rather than reporting a
                // batch insert failure (see InsertBatchFastAsync/InsertBatchIndividuallyAsync), so
                // totalFailed would otherwise read zero here even though input rows were dropped.
                totalFailed += repairTally.Failed;

                // Parser skips never enter a batch, so count them before deciding whether
                // the staging dataset is complete enough to replace an existing target.
                totalFailed += wktGeometryDiagnostics?.UnparseableRecords ?? 0;
                totalFailed += unreadableFeatures.Count + rowScreen.Rejected + (keyScreen?.Rejected ?? 0);
                await ReportReaderRowsAsync(
                    request.RowRecorder,
                    (sourceRows + rowScreen.Rejected, unreadableFeatures, wktGeometryDiagnostics?.UnparseableRecords ?? 0),
                    cancellationToken);

                var undeclaredCrsWarning = EvaluateUndeclaredCrsScan(undeclaredScan);

                if (loadMode == ImportLoadMode.CreateValidated && csvGeometryDiagnostics is not null)
                {
                    ThrowIfCreateOnlyCsvIncomplete(csvGeometryDiagnostics);
                }

                if (loadMode == ImportLoadMode.CreateValidated && (totalFailed > 0 || totalImported == 0))
                {
                    throw new InvalidDataException("Create-only import requires a nonempty dataset with every source feature imported.");
                }

                // For a replace, the load streamed into the staging sibling. Promote it over the
                // live target unless doing so would destroy a prior COMPLETE dataset: when a target
                // already existed and this load dropped rows (skip/continue), promoting the
                // incomplete staging sibling would silently replace a complete dataset with a
                // partial one. A first-ever replace into a brand-new target has nothing to
                // protect, so it still promotes imported rows even with dropped rows — that is a
                // normal partial import, not data loss. A load with no imported rows is discarded.
                // Append into an owned target uses the same sibling and merges only after the
                // whole file has loaded, so a failure before that merge leaves the live table as it was.
                var replacementBlocked = loadMode == ImportLoadMode.Replace && hadExistingTarget && totalFailed > 0;
                var stagesIntoSibling = loadMode.SwapsInWholeTable() || appendUsesStaging;
                IReadOnlyList<ImportTypedColumn> typedColumns = [];
                IReadOnlyList<string> appendFitWarnings = [];
                ImportAddedColumns.TableBeforeImport? appendedTable = null;
                if (stagesIntoSibling)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (loadMode.SwapsInWholeTable())
                {
                    if (replacementBlocked || totalImported == 0)
                    {
                        await DropLoadStagingAsync(connection, (loadMode, targetSchema, allowedTableName, loadTableName), CancellationToken.None);
                    }
                    else
                    {
                        // Finish schema promotion before the swap. If it fails, the existing
                        // live dataset remains intact and the staging table is discarded.
                        typedColumns = await PromoteTypedColumnsAsync(
                            connection, new TypedColumnPromotion(targetSchema, loadTableName, [.. typedColumnInference.Resolve()]), cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        await SwapStagingTableAsync(
                            connection,
                            new StagingPromotion(targetSchema, allowedTableName, loadTableName)
                            {
                                LoadMode = loadMode,
                                FeatureCount = totalImported,
                                CommitParticipant = request.CommitParticipant,
                                ReplacementAdmission = request.ReplacementAdmission,
                                PublishingServiceName = request.PublishingServiceName,
                                StorageSrid = request.TargetSrid!.Value,
                                CoordinateEpoch = coordinateEpoch,
                                ExpectedIdentity = target.LiveIdentity,
                                KeyField = keyScreen?.Key,
                                JobId = request.ReportId,
                            },
                            CancellationToken.None);
                        dataCommitted = true;
                    }
                }
                else if (appendUsesStaging)
                {
                    if (totalImported == 0)
                    {
                        await DropLoadStagingAsync(connection, (loadMode, targetSchema, allowedTableName, loadTableName), CancellationToken.None);
                    }
                    else
                    {
                        appendedTable = hadExistingTarget ? await ImportAddedColumns.ReadBeforeAppendAsync(
                            connection, new(_schemaConfiguration.MetadataSchema, targetSchema, allowedTableName), cancellationToken) : null;
                        appendFitWarnings = await AppendStagingIntoTargetAsync(
                            connection,
                            new StagedAppend(targetSchema, allowedTableName, loadTableName)
                            {
                                FeatureCount = totalImported,
                                CommitParticipant = request.CommitParticipant,
                                StorageSrid = request.TargetSrid!.Value,
                                CoordinateEpoch = coordinateEpoch,
                                ExpectedIdentity = target.LiveIdentity,
                                IsNewTarget = !hadExistingTarget,
                                KeyField = keyScreen?.Key,
                                AppendOnceId = request.AppendOnceId
                            },
                            CancellationToken.None);
                        dataCommitted = true;
                    }
                }
                else if (totalImported > 0)
                {
                    // Direct append and upsert already wrote the live table. Later cancellation
                    // must not reclassify that write as if it had been rolled back.
                    dataCommitted = true;
                }

                var discardsCreatedTarget = totalImported == 0 && await DiscardIfCreatedAsync(connection, createdTarget, request.RowRecorder);
                var completionWarningsBuilder = new List<string>(warnings.Length + 2);
                completionWarningsBuilder.AddRange(warnings);
                if (undeclaredCrsWarning is not null)
                {
                    completionWarningsBuilder.Add(undeclaredCrsWarning);
                }
                completionWarningsBuilder.AddRange(hiddenSourceWarnings.Values);
                completionWarningsBuilder.AddRange(columnNames.Warnings());
                completionWarningsBuilder.AddRange(appendFitWarnings);
                completionWarningsBuilder.AddRange(directFitWarnings.Distinct(StringComparer.Ordinal));
                if (csvGeometryDiagnostics is { UnparseableGeometryRows: > 0 })
                {
                    completionWarningsBuilder.Add(string.Format(
                        null, _csvUnparseableGeometryWarningFormat, csvGeometryDiagnostics.UnparseableGeometryRows));
                }

                if (csvGeometryDiagnostics is { GeometrySourceMapped: false })
                {
                    completionWarningsBuilder.Add(CsvWithoutGeometryWarning);
                }

                if (csvGeometryDiagnostics is { FallbackEncodingName: { } fallbackEncoding })
                {
                    completionWarningsBuilder.Add(string.Format(null, _csvFallbackEncodingWarningFormat, fallbackEncoding));
                }

                if (wktGeometryDiagnostics is { UnparseableRecords: > 0 })
                {
                    completionWarningsBuilder.Add(string.Format(
                        null, _wktUnparseableGeometryWarningFormat, wktGeometryDiagnostics.UnparseableRecords));
                }

                // CSV address rows that could not be geocoded were imported without geometry; surface
                // a summary warning plus per-row issues so callers can report/repair individual rows.
                IReadOnlyList<ImportValidationIssue> rowIssues = [];
                if (csvGeometryDiagnostics is { GeocodeFailureCount: > 0 })
                {
                    completionWarningsBuilder.Add(string.Format(
                        null, _csvGeocodeFailureWarningFormat, csvGeometryDiagnostics.GeocodeFailureCount));
                    rowIssues = [.. csvGeometryDiagnostics.GeocodeFailures.Select(static failure =>
                ImportValidationIssue.Create(
                    ImportValidationErrorCodes.AddressGeocodeFailed,
                    failure.Address.Length == 0
                        ? "The address column was empty; the row was imported without geometry."
                        : $"Address '{failure.Address}' could not be geocoded; the row was imported without geometry.",
                    featureIndex: failure.RowNumber - 1))];
                }

                rowIssues = unreadableFeatures.Report(completionWarningsBuilder, rowIssues);
                if (_limits.ContinueOnError && totalFailed > 0)
                {
                    completionWarningsBuilder.Add(string.Format(null, _partialImportWarningFormat, totalFailed));
                }

                // Every repair, skip and projection fit is reported, so the geometry gate never silently rewrites input.
                completionWarningsBuilder.AddRange(repairTally.Warnings());

                // A newly created direct target receives inference after its batches.
                // Existing contracts are preserved inside each batch transaction.
                if (directBatchAttempted && !hadExistingTarget && !discardsCreatedTarget)
                {
                    await RefreshImportedGeometryTypeAsync(
                        connection, targetSchema, allowedTableName, CancellationToken.None);
                }

                if (dataCommitted)
                {
                    if (!loadMode.SwapsInWholeTable())
                    {
                        // Append and upsert write to the live table. Refresh their projections
                        // before reporting completion, even if cancellation arrived after commit.
                        // Direct writes add typed columns only here, so the columns they add are the ones missing now.
                        appendedTable ??= hadExistingTarget ? await ImportAddedColumns.ReadBeforeAppendAsync(
                            connection, new(_schemaConfiguration.MetadataSchema, targetSchema, allowedTableName), CancellationToken.None) : null;
                        typedColumns = await PromoteTypedColumnsAsync(
                            connection,
                            new TypedColumnPromotion(targetSchema, allowedTableName, [.. typedColumnInference.Resolve()]) { Appended = appendedTable },
                            CancellationToken.None);
                        completionWarningsBuilder.AddRange(await StoreKeyFieldAsync(
                            connection, (targetSchema, allowedTableName), appendUsesStaging ? null : keyScreen?.Key));
                    }

                    try
                    {
                        await AnalyzeTableAsync(connection, targetSchema, allowedTableName, CancellationToken.None);
                    }
                    catch (Exception analyzeException) when (analyzeException is not OutOfMemoryException)
                    {
                        // The rows are already committed. An ANALYZE failure must not turn that
                        // into a failed import or skip the completion record.
                        ImportLog.AnalyzeAfterCommitFailed(_logger, analyzeException, targetSchema, allowedTableName);
                        completionWarningsBuilder.Add(
                            "Table statistics could not be refreshed after the import was committed; the imported rows were kept.");
                    }
                }

                if (dataCommitted && !discardsCreatedTarget)
                {
                    await ImportSourceNames.RecordAsync(
                        connection,
                        new ImportSourceNames.RenamedColumns(targetSchema, allowedTableName, columnNames.RenamedProperties),
                        CancellationToken.None);
                }

                // After promotion, so the warnings match the columns the table publishes.
                completionWarningsBuilder.AddRange(typedColumnInference.SkippedNameWarnings(dataCommitted ? typedColumns : null));
                if (dataCommitted)
                {
                    completionWarningsBuilder.AddRange(sourceIds.Warnings(typedColumns));
                    completionWarningsBuilder.AddRange(typedColumnInference.ValueWarnings(typedColumns));
                    if (hadExistingTarget)
                    {
                        await AppendManagedLayerWarningAsync(connection, (targetSchema, allowedTableName), completionWarningsBuilder);
                    }
                }

                if (dataCommitted && cancellationToken.IsCancellationRequested)
                {
                    completionWarningsBuilder.Add(
                        "Import was cancelled after the data was committed. The imported rows were kept.");
                }

                string[] completionWarnings = [.. completionWarningsBuilder];

                // A committed create-only publication remains successful if its notification sink fails;
                // other modes keep their existing progress semantics.
                var completion = new ImportProgress
                {
                    JobId = jobId,
                    Status = ImportStatus.Completed,
                    FeaturesProcessed = totalImported,
                    FailedFeatures = totalFailed,
                    RepairedFeatures = repairTally.Repaired,
                    BatchesCommitted = batchesCommitted,
                    TableName = request.TableName,
                    FileName = request.FileName,
                    SourceKind = request.SourceKind,
                    SourceUrl = request.SourceUrl,
                    CloudFileId = request.CloudFileId,
                    UploadId = request.UploadId,
                    Format = format,
                    StartedAt = startTime,
                    CompletedAt = DateTimeOffset.UtcNow,
                    BytesRead = fileStream.CanSeek ? fileStream.Position : 0,
                    TotalBytes = fileStream.CanSeek ? fileStream.Length : null,
                    Warnings = completionWarnings,
                    CurrentPhase = "Import completed"
                };
                if (dataCommitted && loadMode == ImportLoadMode.CreateValidated)
                {
                    ReportCommittedCompletion(progress, completion);
                }
                else
                {
                    progress?.Report(completion);
                }

                var targetChange = dataCommitted ? await TargetAfterLoadAsync(connection, target.Change, (targetSchema, allowedTableName)) : target.Change;
                return (totalImported, totalFailed, repairTally.Repaired, completionWarnings, rowIssues, allowedTableName, replacementBlocked, typedColumns, request.TargetSrid!.Value, targetChange, keyScreen?.Key.Name);
            }
            catch when (createdTarget is not null && (directBatchAttempted || !dataCommitted))
            {
                // A direct load into a table this import created; the failed import removes the table.
                await DiscardIfCreatedAsync(connection, createdTarget, request.RowRecorder);
                throw;
            }
            catch when (directBatchAttempted)
            {
                await ReconcileInterruptedDirectImportAsync(connection, (targetSchema, allowedTableName));
                throw;
            }
            catch when ((loadMode.SwapsInWholeTable() || appendUsesStaging) && !dataCommitted)
            {
                try
                {
                    await DropLoadStagingAsync(connection, (loadMode, targetSchema, allowedTableName, loadTableName), CancellationToken.None);
                }
                // codeql[cs/catch-of-all-exceptions]: cleanup failure must not mask the original replace error, which is rethrown below
                catch (Exception cleanupEx)
                {
                    ImportLog.StagingTableCleanupFailed(_logger, cleanupEx, targetSchema, allowedTableName);
                }

                throw;
            }
        }
        finally
        {
            if (replaceLock is not null)
            {
                await replaceLock.DisposeAsync();
            }
        }
    }

    private sealed record DirectExistingTargetCrsPreflight(Stream Stream, SupportedFileFormat Format, int SourceSrid)
    {
        public int? RequestedSourceSrid { get; init; }

        public CsvImportOptions? CsvOptions { get; init; }

        public required string[] Warnings { get; init; }

        public bool ChecksUndeclaredCrs { get; init; }
    }

    private sealed record SourceCrsPassCheck(int SourceSrid, Func<int> SkippedRows)
    {
        public bool ChecksMixedSourceCrs { get; init; }

        public CoordinateScan? UndeclaredScan { get; init; }
    }

    private async Task<string[]> PreflightDirectExistingTargetCrsAsync(
        DirectExistingTargetCrsPreflight preflight,
        CancellationToken cancellationToken)
    {
        var warnings = preflight.Warnings;
        if (preflight.ChecksUndeclaredCrs)
        {
            var decision = await DecideUndeclaredCrsAsync(
                new(preflight.Stream, preflight.Format, preflight.CsvOptions), cancellationToken);
            if (!decision.Srid.HasValue)
            {
                throw new ImportSridValidationException(SourceSridRequiredIssues(decision.RefusalMessage!));
            }

            if (decision.Warning is not null)
            {
                warnings = [.. warnings, decision.Warning];
            }
        }

        if (preflight.Format is SupportedFileFormat.Csv or SupportedFileFormat.Wkt
            && !preflight.RequestedSourceSrid.HasValue
            && await FindMixedSourceCrsAsync(
                preflight.Stream,
                new SourceCrsUniformityCheck(preflight.Format, preflight.SourceSrid, preflight.CsvOptions),
                cancellationToken) is { } mixedSourceCrs)
        {
            throw new ImportSridValidationException(
                [ImportValidationIssue.Create(ImportValidationErrorCodes.SourceSridHeterogeneous, mixedSourceCrs)]);
        }

        return warnings;
    }

    private static async IAsyncEnumerable<IFeature> ObserveSourceCrsPassAsync(
        IAsyncEnumerable<IFeature> features,
        SourceCrsPassCheck check,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var read = 0;
        await foreach (var feature in features.WithCancellation(cancellationToken))
        {
            var row = ++read + check.SkippedRows();
            if (check.ChecksMixedSourceCrs && HasConflictingSourceSrid(feature, check.SourceSrid))
            {
                var message = FormattableString.Invariant(
                    $"Row {row} is in EPSG:{feature.Geometry!.SRID}, but the file is read as EPSG:{check.SourceSrid}. ")
                    + "Import each coordinate system separately or supply a source SRID override.";
                throw new ImportSridValidationException(
                    [ImportValidationIssue.Create(ImportValidationErrorCodes.SourceSridHeterogeneous, message)]);
            }

            check.UndeclaredScan?.Add(feature);
            yield return feature;
        }
    }

    private Task<string[]> PrepareDirectTargetCrsAsync(StreamingImportPlan plan, CancellationToken cancellationToken)
        => PreflightDirectExistingTargetCrsAsync(
            new(plan.FileStream, plan.Format, plan.SourceSrid)
            {
                RequestedSourceSrid = plan.Request.SourceSrid,
                CsvOptions = plan.Request.CsvOptions,
                Warnings = plan.Warnings,
                ChecksUndeclaredCrs = plan.ChecksUndeclaredCrsInPass,
            },
            cancellationToken);

    private static (string[] Warnings, CoordinateScan? UndeclaredScan, bool ChecksMixedSourceCrsInPass) CreateSinglePassCrsState(
        StreamingImportPlan plan)
        => (
            plan.Warnings,
            plan.ChecksUndeclaredCrsInPass ? new CoordinateScan() : null,
            plan.Format is SupportedFileFormat.Csv or SupportedFileFormat.Wkt && !plan.Request.SourceSrid.HasValue);

    private static string? EvaluateUndeclaredCrsScan(CoordinateScan? undeclaredScan)
    {
        if (undeclaredScan is null)
        {
            return null;
        }

        var decision = DecideUndeclaredCrs(undeclaredScan);
        return decision.Srid.HasValue
            ? decision.Warning
            : throw new ImportSridValidationException(SourceSridRequiredIssues(decision.RefusalMessage!));
    }

    // An upsert that found no table creates the live table itself; replace, create, and staged append swap theirs in.
    private static CreatedTarget? CreatedTargetOf(
        ImportTargetPreparation target, ImportLoadMode loadMode, (string Schema, string Table) name)
        => !target.HadExistingTarget && !loadMode.SwapsInWholeTable() && target.LiveIdentity is { } identity
            ? new CreatedTarget(name.Schema, name.Table, identity)
            : null;

    // Cleanup must not mask the import's own outcome: its error, or its no-rows result.
    private async Task<bool> DiscardIfCreatedAsync(
        NpgsqlConnection connection, CreatedTarget? target, Honua.Core.Features.Import.Reports.ImportReportRecorder? rowRecorder)
    {
        if (target is null)
        {
            return false;
        }

        try
        {
            if (await DiscardCreatedTargetAsync(connection, target, CancellationToken.None))
            {
                rowRecorder?.ClearRowsKept();
            }
        }
        // codeql[cs/catch-of-all-exceptions]: cleanup failure must not mask the import's own outcome
        catch (Exception cleanupEx)
        {
            ImportLog.CreatedTargetCleanupFailed(_logger, cleanupEx, target.Schema, target.Table);
        }

        return true;
    }

    // A direct batch may have committed into an existing table before cancellation or a reader/progress
    // failure. Reconcile its projections even when the import cannot finish.
    private async Task ReconcileInterruptedDirectImportAsync(NpgsqlConnection connection, (string Schema, string Table) target)
    {
        try
        {
            await PromoteTypedColumnsAsync(
                connection, new TypedColumnPromotion(target.Schema, target.Table, []), CancellationToken.None);
        }
        catch (Exception refreshEx) when (refreshEx is not OutOfMemoryException)
        {
            ImportLog.TypedColumnsRecoveryFailed(_logger, refreshEx, target.Schema, target.Table);
        }
    }

    internal static bool ShouldApplyDetectedSourceSrid(
        SupportedFileFormat format,
        int? requestedSourceSrid,
        int featureSrid)
    {
        if (requestedSourceSrid.HasValue || featureSrid <= 0)
        {
            return true;
        }

        return format != SupportedFileFormat.Csv;
    }

    private void RecordImportMetrics(
        string format,
        string mode,
        string status,
        TimeSpan duration,
        long? bytesRead,
        int importedCount,
        int failedCount)
    {
        var tags = new Dictionary<string, string>
        {
            { "format", format },
            { "mode", mode },
            { "status", status }
        };

        _performanceMonitor.RecordHistogram("honua_import_duration_ms", duration.TotalMilliseconds, tags);
        _performanceMonitor.RecordCounter("honua_import_total", 1, tags);
        _performanceMonitor.RecordHistogram("honua_import_features", importedCount, tags);

        if (bytesRead.HasValue)
        {
            _performanceMonitor.RecordHistogram("honua_import_bytes", bytesRead.Value, tags);
        }

        if (failedCount > 0)
        {
            _performanceMonitor.RecordCounter("honua_import_failures_total", failedCount, tags);
        }
    }

    private async Task AppendManagedLayerWarningAsync(
        NpgsqlConnection connection,
        (string Schema, string Table) target,
        List<string> warnings)
    {
        var managedLayers = await PublishedImportLayers.ReadManagedLayerNamesAsync(
            connection,
            new(_schemaConfiguration.MetadataSchema, target.Schema, target.Table),
            CancellationToken.None);
        if (managedLayers.Count > 0)
        {
            warnings.Add(FormatManagedLayersNotUpdatedWarning(managedLayers));
        }
    }

    private static string FormatManagedLayersNotUpdatedWarning(List<string> managedLayers)
    {
        var listed = string.Join(", ", managedLayers.Select(static name => $"'{name}'"));
        return managedLayers.Count == 1
            ? $"Published editable layer {listed} keeps its own managed copy and was not updated by this import; edit the layer's features directly or republish it from the updated table."
            : $"Published editable layers {listed} keep their own managed copies and were not updated by this import; edit each layer's features directly or republish it from the updated table.";
    }
}

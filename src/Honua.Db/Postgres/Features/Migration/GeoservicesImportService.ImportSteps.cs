// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Shared.Models;
using Npgsql;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoservicesImportService
{
    public async Task<GeoservicesImportResult> ImportLayerAsync(
        GeoservicesImportRequest request,
        IProgress<GeoservicesImportProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        ValidateTableName(request.TableName);
        if (request.RequestTimeoutSeconds <= 0)
        {
            throw new ArgumentException("RequestTimeoutSeconds must be greater than zero.", nameof(request));
        }

        var stopwatch = Stopwatch.StartNew();
        var warnings = new List<string>();
        var jobId = string.IsNullOrWhiteSpace(request.JobId)
            ? Guid.NewGuid().ToString("N")[..8]
            : request.JobId;
        var startedAt = DateTimeOffset.UtcNow;
        var targetSchema = ResolveTargetSchema(request.TargetSchema);

        Log.ImportStarting(_logger, request.ServiceUrl, request.LayerId, request.TableName);

        await using var lease = await OpenConnectionAsync(cancellationToken);
        // The import holds a session advisory lock for the whole job. On Lambda it runs on an
        // unpooled connection, so closing it ends the RDS Proxy-pinned session.
        await using var session = await _sessionLockConnections
            .OpenAsync(lease, cancellationToken, hasCallerTransaction: lease.Transaction is not null);
        var connection = session.Connection;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ImportStatementBudget.ApplyToRemoteTransferAsync(transaction, cancellationToken);

        // One import per target table, for the whole job. A retry submitted while the original
        // job is still running, or two imports aimed at the same table, would otherwise race: the loser
        // blocks on the winner's uncommitted catalog rows and then fails opaquely, or replaces the table
        // the winner just committed, or is still publishing, copying attachments into, or reconciling.
        // The lease is session-level so it survives the data commit; the finally below releases it, and a
        // dropped connection (a crashed worker) releases it too.
        var receiptContext = new ImportCommitReceiptContext(connection, transaction, request, targetSchema);
        var lockFailure = await GetTargetLockFailureAsync(receiptContext, stopwatch, cancellationToken);
        if (lockFailure is not null)
        {
            return lockFailure;
        }

        // The step a top-level failure happened in, so the job reports where it failed and
        // whether imported rows had already been committed. The counters are outside the try so a
        // cancellation after commit can still report how many rows landed.
        var stage = ImportFailureStage.DiscoveringLayer;
        var swapState = new ReplacementSwapState { ActiveTransaction = transaction };
        var featuresProcessed = 0;
        var failedFeatures = 0;
        var generatedObjectIds = 0;
        var deferredFeatures = new List<GeoServicesSourceFeature>();
        try
        {
            var committed = await ReadCommittedImportAsync(receiptContext, cancellationToken);
            if (committed is not null)
            {
                return committed;
            }

            _layerPublicationService.RequirePublisher(request);

            // Phase 1: Discover layer metadata
            ReportProgress(progress, jobId, startedAt, GeoservicesImportStatus.Discovering, request,
                "Discovering layer metadata", 0, null);

            var layerInfo = await _restClient.GetLayerInfoAsync(
                request.ServiceUrl,
                request.LayerId,
                request.RequestTimeoutSeconds,
                request.MaxRetries,
                cancellationToken,
                request.Credentials);

            Log.LayerDiscovered(_logger, layerInfo.Name, layerInfo.Fields.Length, layerInfo.FeatureCount);

            warnings.AddRange(GeoservicesImportColumns.DescribeChangedFields(layerInfo));

            if (request.AutoPublish && DescribeBatchRules(layerInfo) is { } batchRules)
            {
                warnings.Add(batchRules);
            }

            var totalFeatures = layerInfo.FeatureCount;
            var batchSize = request.BatchSize ?? layerInfo.MaxRecordCount ?? 1000;
            var sourceSrid = NormalizeGeoServicesWkid(layerInfo.SpatialReferenceWkid)
                ?? NormalizeGeoServicesWkid(layerInfo.Extent?.SpatialReferenceWkid);
            var targetSrid = ResolveTargetSrid(request.TargetSrid, layerInfo);
            var queryOutSrid = NormalizeGeoServicesWkid(request.TargetSrid) ?? (sourceSrid.HasValue ? null : targetSrid);
            var queryOutFields = IncludeObjectIdField(
                request.OutputFields,
                layerInfo.Fields.FirstOrDefault(static field => field.IsObjectId)?.Name);

            // An import that is not a replacement says so instead of failing inside CREATE TABLE.
            // A job restarted after its data committed lands here too, so the message names that case.
            var targetExists = await RelationExistsAsync(connection, targetSchema, request.TableName, cancellationToken);
            if (targetExists && !request.OverwriteExisting)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                stopwatch.Stop();
                return BuildTargetUnavailableResult(
                    request,
                    layerInfo,
                    $"Target table '{request.TableName}' already exists and overwriteExisting is false, so it was not modified. "
                    + "Set overwriteExisting to replace it. A job restarted after its data was committed also reports this; "
                    + "the existing table holds that earlier run's result.",
                    stopwatch.Elapsed);
            }

            // A replacement must never trade a complete prior target for a weaker one, and publishing must
            // not wait for a remote download. It loads and checks rows in a staging table with no lock on the
            // live target, commits staging, and then takes the publish advisory lock FIRST followed by the
            // table swap in a short swap transaction (matching the repo-wide lock-order invariant).
            var replacingExistingTarget = request.OverwriteExisting && targetExists;
            var loadTable = replacingExistingTarget
                ? BuildStagingTableName(request.TableName, jobId)
                : request.TableName;
            var intendedPublication = IntendedPublicationOf(request, targetSchema);
            if (replacingExistingTarget)
            {
                await AdmitPreDownloadAsync(transaction, intendedPublication, cancellationToken);
            }

            var intendedLayer = new GeoservicesLayerPublicationService.IntendedLayer(request, targetSchema, layerInfo);
            await _layerPublicationService.RequireLayerCanBePublishedAsync(_connectionProvider.GetConnectionString(), intendedLayer, cancellationToken);

            // Phase 2: Create table
            stage = ImportFailureStage.CreatingTable;
            ReportProgress(progress, jobId, startedAt, GeoservicesImportStatus.CreatingTable, request,
                "Creating PostGIS table", 0, totalFeatures, layerInfo.Name);

            await CreateTableAsync(connection, targetSchema, loadTable, layerInfo, targetSrid, cancellationToken);

            // Phase 3: Retrieve and insert features
            stage = ImportFailureStage.TransferringFeatures;
            var offset = 0;
            var batchNumber = 0;
            var hasMore = true;
            var objectIdMap = new Dictionary<long, long>();
            var absentGeometryTargetIds = new HashSet<long>();
            var unconvertedGeometryTargetIds = new HashSet<long>();
            var invalidSourceGeometryTargetIds = new HashSet<long>();

            void AbsorbInsertedBatch(InsertFeaturesResult batchInsert, string label)
            {
                featuresProcessed += batchInsert.Inserted;
                failedFeatures += batchInsert.Failed;
                generatedObjectIds += batchInsert.GeneratedObjectIds;
                foreach (var entry in batchInsert.ObjectIdMap)
                {
                    objectIdMap[entry.Key] = entry.Value;
                }

                absentGeometryTargetIds.UnionWith(batchInsert.AbsentGeometryTargetIds ?? []);
                unconvertedGeometryTargetIds.UnionWith(batchInsert.UnconvertedGeometryTargetIds ?? []);
                invalidSourceGeometryTargetIds.UnionWith(batchInsert.InvalidSourceGeometryTargetIds ?? []);
                if (batchInsert.Failed > 0)
                {
                    // Keep the (redacted) reason the database gave, so a rejected geometry or value
                    // is diagnosable from the job rather than only from the server log.
                    warnings.Add(batchInsert.FirstFailureReason is { } reason
                        ? $"{label}: {batchInsert.Failed} features failed to insert; first rejection: {reason}"
                        : $"{label}: {batchInsert.Failed} features failed to insert");
                }
            }
            var seenSourceObjectIds = new HashSet<long>();
            var sourceObjectIds = layerInfo.SupportsPagination == false
                ? await _restClient.QueryObjectIdsAsync(
                    request.ServiceUrl,
                    request.LayerId,
                    request.WhereClause,
                    request.RequestTimeoutSeconds,
                    request.MaxRetries,
                    cancellationToken,
                    request.Credentials)
                : null;
            var objectIdWindowSize = sourceObjectIds is null
                ? batchSize
                : Math.Min(Math.Max(1, batchSize), layerInfo.MaxRecordCount ?? int.MaxValue);
            var objectIdWindows = sourceObjectIds is null
                ? null
                : sourceObjectIds.Chunk(Math.Max(1, objectIdWindowSize)).ToArray();
            const int maxImportPages = 100_000;

            // The source population the transfer starts from, with the import's filter applied. It
            // is compared with the population after the last page, so a source edited mid-transfer is
            // reported rather than implied to be a snapshot, and it is the baseline a filtered import is
            // reconciled against (the discovery count is always unfiltered).
            long? sourceCountBeforeTransfer = sourceObjectIds is not null
                ? sourceObjectIds.Length
                : string.IsNullOrWhiteSpace(request.WhereClause)
                    ? layerInfo.FeatureCount
                    : await TryCountSourceFeaturesAsync(request, cancellationToken);

            while (hasMore && !cancellationToken.IsCancellationRequested &&
                   (objectIdWindows is null || batchNumber < objectIdWindows.Length))
            {
                batchNumber++;
                if (batchNumber > maxImportPages)
                {
                    throw new GeoservicesImportAbortedException(
                        $"ArcGIS import stopped after {maxImportPages} pages because the source did not make pagination progress.");
                }
                ReportProgress(progress, jobId, startedAt, GeoservicesImportStatus.RetrievingFeatures, request,
                    $"Retrieving batch {batchNumber}", featuresProcessed, totalFeatures, layerInfo.Name);

                // Query features from remote service
                var queryResult = await _restClient.QueryFeaturesAsync(
                    request.ServiceUrl,
                    request.LayerId,
                    offset,
                    batchSize,
                    request.WhereClause,
                    queryOutFields,
                    queryOutSrid,
                    request.RequestTimeoutSeconds,
                    request.MaxRetries,
                    cancellationToken,
                    request.Credentials,
                    objectIdWindows is null ? null : objectIdWindows[batchNumber - 1]);

                if (queryResult.Features.Length == 0 && objectIdWindows is null)
                {
                    break;
                }

                // Insert features into PostGIS
                ReportProgress(progress, jobId, startedAt, GeoservicesImportStatus.InsertingFeatures, request,
                    $"Inserting batch {batchNumber} ({queryResult.Features.Length} features)",
                    featuresProcessed, totalFeatures, layerInfo.Name);

                if (objectIdWindows is not null)
                {
                    if (queryResult.ExceededTransferLimit)
                    {
                        throw new GeoservicesImportAbortedException(
                            $"ArcGIS object-id window {batchNumber} exceeded the source transfer limit; the import was not completed.");
                    }

                    var objectIdField = layerInfo.Fields.FirstOrDefault(static field => field.IsObjectId)?.Name;
                    var returnedObjectIds = new HashSet<long>();
                    if (objectIdField is null || queryResult.Features.Any(feature =>
                            !TryReadSourceObjectId(feature, objectIdField, out var returnedObjectId)
                            || !returnedObjectIds.Add(returnedObjectId)))
                    {
                        throw new GeoservicesImportAbortedException(
                            $"ArcGIS object-id window {batchNumber} did not return identifiable source object IDs.");
                    }

                    if (objectIdWindows[batchNumber - 1].Any(objectId => !returnedObjectIds.Contains(objectId)))
                    {
                        throw new GeoservicesImportAbortedException(
                            $"ArcGIS object-id window {batchNumber} did not return every requested source object ID.");
                    }
                }

                var newFeatures = FilterUnseenFeatures(
                    queryResult.Features,
                    layerInfo,
                    seenSourceObjectIds,
                    objectIdWindows is null ? null : objectIdWindows[batchNumber - 1]);
                if (newFeatures.Length == 0)
                {
                    if (objectIdWindows is null)
                    {
                        throw new GeoservicesImportAbortedException(
                            "ArcGIS import stopped because the source returned no pagination progress.");
                    }

                    throw new GeoservicesImportAbortedException(
                        $"ArcGIS object-id window {batchNumber} returned no requested features.");
                }

                var batchInsert = await InsertFeaturesAsync(
                    connection,
                    transaction,
                    targetSchema,
                    loadTable,
                    layerInfo,
                    newFeatures,
                    new FeatureInsert(targetSrid),
                    cancellationToken);
                AbsorbInsertedBatch(batchInsert, $"Batch {batchNumber}");
                deferredFeatures.AddRange(batchInsert.Deferred);

                Log.BatchCompleted(_logger, batchNumber, batchInsert.Inserted, batchInsert.Failed, featuresProcessed);

                offset += queryResult.Features.Length;
                hasMore = objectIdWindows is not null
                    ? batchNumber < objectIdWindows.Length
                    : queryResult.ExceededTransferLimit || queryResult.Features.Length == batchSize;
            }

            // The loop stops polling the source once the token fires. Surface that as a
            // cancellation (rolled back below, so a replaced target is retained) rather than letting it
            // read as a generic incomplete transfer.
            cancellationToken.ThrowIfCancellationRequested();

            if (deferredFeatures.Count > 0)
            {
                var deferred = new DeferredFeatures(transaction, (targetSchema, loadTable), layerInfo) { Features = [.. deferredFeatures], TargetSrid = targetSrid };
                AbsorbInsertedBatch(await InsertDeferredFeaturesAsync(deferred, cancellationToken), "Features without a source OBJECTID");
            }

            if (objectIdWindows is { } && batchNumber < objectIdWindows.Length)
            {
                throw new GeoservicesImportAbortedException("ArcGIS object-id window import did not process all source object IDs.");
            }

            if (replacingExistingTarget && failedFeatures > 0)
            {
                // Refuse the swap. Committing here would replace a complete prior target with
                // one missing the records that failed to load; the rollback discards the staging table
                // and the prior target was never touched.
                await transaction.RollbackAsync(CancellationToken.None);
                stopwatch.Stop();
                Log.ReplacementRefused(_logger, request.TableName, failedFeatures);
                return BuildReplacementRefusedResult(
                    request, layerInfo, featuresProcessed, failedFeatures, warnings, stopwatch.Elapsed);
            }

            stage = ImportFailureStage.Finalizing;

            // The per-window buffers are finished with. Release them before the source is enumerated
            // again, so the comparison adds at most one object-ID array to the import's footprint.
            seenSourceObjectIds.Clear();
            seenSourceObjectIds.TrimExcess();
            objectIdWindows = null;

            // Close the bracket around the transfer before committing, so a source that changed
            // while it was being read is recorded against exactly the data being committed.
            var sourceSnapshot = await CaptureSourceSnapshotAsync(
                request,
                sourceObjectIds,
                sourceCountBeforeTransfer,
                cancellationToken);

            if (replacingExistingTarget)
            {
                RequireCompleteRead(sourceSnapshot, featuresProcessed, request.TableName);
            }

            await AdvanceObjectIdSequenceAsync(transaction, (targetSchema, loadTable), cancellationToken);
            if (generatedObjectIds > 0)
            {
                warnings.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{generatedObjectIds} feature(s) had no readable source OBJECTID and received new object IDs; ids held by other systems do not reach them."));
            }

            // Phase 4: Create spatial index
            ReportProgress(progress, jobId, startedAt, GeoservicesImportStatus.Publishing, request,
                "Creating spatial index", featuresProcessed, totalFeatures, layerInfo.Name);

            await IndexAndAnalyzeAsync((connection, targetSchema, loadTable), layerInfo, cancellationToken);

            IReadOnlyList<int> replacedLayerIds = [];
            if (replacingExistingTarget)
            {
                var replacement = new GeoservicesLayerPublicationService.StagedLayer(intendedLayer, intendedPublication.Table, loadTable);
                replacedLayerIds = await CommitStagingAndSwapAsync((swapState, transaction), (intendedPublication, replacement), cancellationToken);
            }

            await PrepareImportCommitAsync(receiptContext with
            {
                Transaction = swapState.ActiveTransaction!,
                Features = featuresProcessed,
                Failures = failedFeatures
            }, cancellationToken);

            stage = ImportFailureStage.Committing;
            await swapState.ActiveTransaction!.CommitSafelyAsync(cancellationToken);
            swapState.StagingTable = null;
            stage = ImportFailureStage.AfterCommit;

            var replacedTable = replacingExistingTarget
                ? new GeoservicesLayerPublicationService.ReplacedTable(_connectionProvider.GetConnectionString(), targetSchema, request.TableName)
                {
                    LayerIds = replacedLayerIds,
                    Warnings = warnings,
                    Attachments = _attachmentStore is IImportedAttachmentStore importedAttachments
                        ? new(GeoservicesLayerPublicationService.ComputeAttachmentImportSource(request), objectIdMap, importedAttachments)
                        {
                            Warnings = warnings
                        }
                        : null
                }
                : null;
            PublishedLayerSummary? publishedLayer = null;
            if (request.AutoPublish)
            {
                publishedLayer = await _layerPublicationService.PublishOrRefreshReplacedTableAsync(replacedTable, () => _layerPublicationService.TryPublishImportedLayerAsync(
                    request,
                    targetSchema,
                    layerInfo,
                    warnings,
                    progress,
                    jobId,
                    startedAt,
                    featuresProcessed,
                    _connectionProvider.GetConnectionString(),
                    cancellationToken,
                    supportsAttachments: layerInfo.HasAttachments && request.ImportAttachments && _attachmentStore is not null,
                    replacingExistingTarget: replacingExistingTarget,
                    replacedSourceObjectIds: replacingExistingTarget ? objectIdMap : null,
                    importedAttachmentStore: _attachmentStore as IImportedAttachmentStore))
                    .ConfigureAwait(false);
            }
            else if (replacedTable is not null)
            {
                await _layerPublicationService.RefreshLayersOfReplacedTableAsync(replacedTable);
            }

            // Attachment accounting is kept on its own evidence (advertised / copied / failed /
            // unreadable-inventory) so attachment parity is decided independently of feature counts.
            MigrationFidelityAttachmentInput? attachmentFidelity = null;
            var attachmentCount = 0;
            var failedAttachments = 0;
            if ((layerInfo.HasAttachments || replacingExistingTarget)
                && request.ImportAttachments
                && publishedLayer != null
                && _attachmentStore != null)
            {
                var attachmentOutcome = await CopyAttachmentsAsync(
                    request,
                    layerInfo,
                    publishedLayer.StorageLayerId,
                    objectIdMap,
                    warnings,
                    progress,
                    jobId,
                    startedAt,
                    featuresProcessed,
                    cancellationToken).ConfigureAwait(false);

                attachmentCount = attachmentOutcome.Copied;
                failedAttachments = attachmentOutcome.Failed;
                attachmentFidelity = new MigrationFidelityAttachmentInput
                {
                    Advertised = attachmentOutcome.Advertised,
                    Copied = attachmentOutcome.Copied,
                    Failed = attachmentOutcome.Failed,
                    UnverifiedParents = attachmentOutcome.UnverifiedParents,
                    TargetUnverified = attachmentOutcome.TargetUnverified
                };
            }
            else if (layerInfo.HasAttachments && request.ImportAttachments && _attachmentStore == null)
            {
                warnings.Add(
                    "Layer advertises attachments, but no attachment store is registered; attachments were not copied.");
                attachmentFidelity = new MigrationFidelityAttachmentInput { CopySkipped = true };
            }
            else if (layerInfo.HasAttachments)
            {
                attachmentFidelity = new MigrationFidelityAttachmentInput { CopySkipped = true };
            }

            // Phase 5: Validating â€” reconcile the published layer against the apply-time source
            // snapshot before declaring the import complete. A hard finding routes the run to
            // NeedsReview instead of Completed; warn findings are recorded but do
            // not block. Reconciliation runs outside the import transaction (which is already
            // committed) because it probes the published, queryable layer.
            GeoservicesReconciliationGateOutcome reconciliation = GeoservicesReconciliationGateOutcome.Skipped;
            if (publishedLayer is not null && _layerPublicationService.ReconciliationEnabled)
            {
                ReportProgress(progress, jobId, startedAt, GeoservicesImportStatus.Validating, request,
                    "Reconciling published layer against source snapshot",
                    featuresProcessed, featuresProcessed, layerInfo.Name, publishedLayer.StorageLayerId,
                    attachmentsProcessed: attachmentCount, failedAttachments: failedAttachments);

                // A filtered import is reconciled against the filtered source. The discovery count
                // is always unfiltered, so the transfer's filtered baseline stands in for it.
                var reconciliationSource = string.IsNullOrWhiteSpace(request.WhereClause)
                    ? layerInfo
                    : layerInfo with
                    {
                        FeatureCount = sourceCountBeforeTransfer is { } filteredCount ? (int)filteredCount : null
                    };

                var queriedSourceExtent = string.IsNullOrEmpty(layerInfo.GeometryType)
                    ? null
                    : await TryQuerySourceExtentAsync(request, cancellationToken).ConfigureAwait(false);
                reconciliation = await _layerPublicationService.RunReconciliationGateAsync(
                    request,
                    jobId,
                    reconciliationSource,
                    publishedLayer,
                    cancellationToken,
                    new SourceGeometryCensus
                    {
                        AbsentTargetFeatureIds = absentGeometryTargetIds,
                        UnconvertedTargetFeatureIds = unconvertedGeometryTargetIds,
                        InvalidTargetFeatureIds = invalidSourceGeometryTargetIds
                    },
                    queriedSourceExtent).ConfigureAwait(false);
            }

            stopwatch.Stop();

            if (unconvertedGeometryTargetIds.Count > 0)
            {
                warnings.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{unconvertedGeometryTargetIds.Count} feature(s) were saved with a null geometry because the source geometry could not be converted."));
            }

            // One verdict, not two. Data-movement reconciliation, catalog (schema/domain/
            // identifier/subtype) reconciliation, dropped records, lost attachments and deferred
            // relationships all fold into a single fidelity evaluation. Any blocking difference
            // routes the run to NeedsReview; a check that never executed downgrades the run to
            // 'unverified' rather than letting it be reported as a full-fidelity migration.
            var columnMap = GeoservicesImportColumns.Map(layerInfo);
            var editorTrackingResolution = GeoservicesImportColumns.ResolveEditorTracking(layerInfo, columnMap);
            var truncatedMetadata = CollectTruncatedMetadata(layerInfo);
            var fidelity = MigrationFidelityEvaluator.Evaluate(new MigrationFidelityEvaluationInput
            {
                LayerName = string.IsNullOrWhiteSpace(layerInfo.Name) ? request.TableName : layerInfo.Name,
                DataReconciliation = reconciliation.Artifact,
                DataReconciliationExecuted = reconciliation.DataCheckExecuted,
                CatalogReconciliation = reconciliation.CatalogReport,
                CatalogReconciliationExecuted = reconciliation.CatalogCheckExecuted,
                PublishedTarget = publishedLayer is not null,
                PublishRequested = request.AutoPublish,
                FailedFeatures = failedFeatures,
                FeaturesProcessed = featuresProcessed,
                SourceCountBeforeTransfer = sourceCountBeforeTransfer,
                UnconvertedGeometryCount = unconvertedGeometryTargetIds.Count,
                Attachments = attachmentFidelity,
                Relationships = request.DeferRelationshipApplyToBatch
                    ? []
                    : DescribeUnappliedSourceRelationships(layerInfo, publishedLayer?.StorageLayerId),
                SourceSnapshot = sourceSnapshot,
                TruncatedMetadata = truncatedMetadata,
                UnsupportedMetadata = CollectUnsupportedMetadata(layerInfo),
                EditorTracking = editorTrackingResolution.MissingFields.Length > 0
                    ? new MigrationFidelityEditorTrackingInput { MissingFields = editorTrackingResolution.MissingFields }
                    : null
            });

            foreach (var difference in fidelity.Differences)
            {
                Log.FidelityDifference(_logger, request.TableName, difference.Code, difference.Severity, difference.Summary);
            }

            if (fidelity.IsBlocking)
            {
                var reviewReason = fidelity.BlockingReason
                    ?? "Post-publish reconciliation reported a blocking discrepancy.";
                Log.ReconciliationGateBlocked(_logger, request.TableName, reviewReason);

                ReportProgress(progress, jobId, startedAt, GeoservicesImportStatus.NeedsReview, request,
                    "Import published but requires operator review (fidelity gate)",
                    featuresProcessed,
                    featuresProcessed,
                    layerInfo.Name,
                    publishedLayer?.StorageLayerId,
                    attachmentsProcessed: attachmentCount,
                    failedAttachments: failedAttachments,
                    reconciliationArtifact: reconciliation.Artifact,
                    catalogReconciliationReport: reconciliation.CatalogReport,
                    fidelityVerdict: fidelity.Verdict,
                    fidelityDifferences: fidelity.Differences);

                return GeoservicesImportResult.CreateNeedsReview(
                    request.TableName,
                    request.ServiceUrl,
                    request.LayerId,
                    featuresProcessed,
                    failedFeatures,
                    publishedLayer?.StorageLayerId,
                    publishedLayer?.ServiceName ?? request.ServiceName,
                    layerInfo.Name,
                    stopwatch.Elapsed,
                    warnings,
                    attachmentCount,
                    failedAttachments,
                    reconciliation.Artifact,
                    reconciliation.CatalogReport,
                    reviewReason,
                    fidelity.Verdict,
                    fidelity.Differences);
            }

            Log.ImportCompleted(_logger, request.TableName, featuresProcessed, failedFeatures,
                stopwatch.Elapsed.TotalSeconds);

            // Report final progress
            ReportProgress(progress, jobId, startedAt, GeoservicesImportStatus.Completed, request,
                publishedLayer == null ? "Import completed" : "Import completed and layer published",
                featuresProcessed,
                featuresProcessed,
                layerInfo.Name,
                publishedLayer?.StorageLayerId,
                attachmentsProcessed: attachmentCount,
                failedAttachments: failedAttachments,
                reconciliationArtifact: reconciliation.Artifact,
                catalogReconciliationReport: reconciliation.CatalogReport,
                fidelityVerdict: fidelity.Verdict,
                fidelityDifferences: fidelity.Differences);

            return GeoservicesImportResult.CreateSuccess(
                request.TableName,
                request.ServiceUrl,
                request.LayerId,
                featuresProcessed,
                failedFeatures,
                publishedLayer?.StorageLayerId,
                publishedLayer?.ServiceName ?? request.ServiceName,
                layerInfo.Name,
                duration: stopwatch.Elapsed,
                warnings: warnings,
                attachmentCount: attachmentCount,
                failedAttachments: failedAttachments,
                reconciliationArtifact: reconciliation.Artifact,
                catalogReconciliationReport: reconciliation.CatalogReport,
                fidelityVerdict: fidelity.Verdict,
                fidelityDifferences: fidelity.Differences);
        }
        catch (Exception ex) when (stage == ImportFailureStage.Committing && ex is not OutOfMemoryException)
        {
            if (!IsDefiniteCommitRejection(ex))
            {
                // Commit outcome is unknown; avoid dropping a staging table the server may have already renamed.
                swapState.StagingTable = null;
            }

            // Release the connection/target lock before the worker resolves the receipt on a fresh connection.
            throw new GeoservicesImportCommitOutcomeUnknownException(ex);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (stage == ImportFailureStage.AfterCommit)
            {
                // Publishing, attachment copy and reconciliation run after the data commit.
                // A caller cancel here must not be reported as if the rows were rolled back.
                stopwatch.Stop();
                Log.ImportCancelled(_logger, request.TableName);
                warnings.Add(
                    "Import was cancelled after the data was committed. Imported rows were already committed; check the target table, its publication, and any partial attachment copy before retrying.");
                return GeoservicesImportResult.CreateFailure(
                    request.TableName,
                    request.ServiceUrl,
                    request.LayerId,
                    "Import was cancelled after the data was committed. Imported rows were already committed; check the target table, its publication, and any partial attachment copy before retrying.",
                    stopwatch.Elapsed) with
                {
                    NeedsReview = true,
                    DataCommitted = true,
                    FeatureCount = featuresProcessed,
                    FailedFeatures = failedFeatures,
                    Warnings = warnings,
                    ServiceName = request.ServiceName
                };
            }

            await RollbackAfterFailureAsync(swapState.ActiveTransaction, stage, request.TableName);
            Log.ImportCancelled(_logger, request.TableName);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Top-level import failure: roll back, log, and map to a sanitized failure result via
            // BuildImportFailureMessage rather than leaking the raw exception to the caller. The
            // rollback is guarded, so a failed cleanup can never replace the error being reported.
            await RollbackAfterFailureAsync(swapState.ActiveTransaction, stage, request.TableName);
            stopwatch.Stop();
            Log.ImportFailed(_logger, request.TableName, ex);

            return GeoservicesImportResult.CreateFailure(
                request.TableName,
                request.ServiceUrl,
                request.LayerId,
                BuildImportFailureMessage(ex, stage),
                stopwatch.Elapsed) with
            {
                ErrorCode = stage != ImportFailureStage.AfterCommit && ImportTargetDependencies.IsFailure(ex) ? ImportTargetDependencies.Code
                    : ex is ImportTableOwnershipException ? ImportTableOwnershipException.Code
                    : ex is ImportTargetPublishedElsewhereException ? ImportValidationErrorCodes.TargetPublishedElsewhere
                    : AbortCodeOf(ex),
                DataCommitted = stage == ImportFailureStage.AfterCommit,
                FeatureCount = featuresProcessed,
                FailedFeatures = failedFeatures,
                Warnings = warnings,
                ServiceName = request.ServiceName
            };
        }
        finally
        {
            await ReleaseSwapResourcesAsync(swapState, (connection, targetSchema));

            // Every path out of the job ends the target lease, after its transaction has committed
            // or rolled back. A failure here only means the connection is gone, which releases it anyway.
            try
            {
                await ReleaseTargetImportLockAsync(connection, targetSchema, request.TableName);
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
            {
                Log.TargetLeaseReleaseFailed(_logger, request.TableName, ex);
            }
        }
    }

    internal enum ImportFailureStage
    {
        DiscoveringLayer,

        CreatingTable,

        TransferringFeatures,

        Finalizing,

        Committing,

        AfterCommit
    }

    private async Task RollbackAfterFailureAsync(NpgsqlTransaction? transaction, ImportFailureStage stage, string tableName)
    {
        if (transaction is null || stage == ImportFailureStage.AfterCommit)
        {
            return;
        }

        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception rollbackException) when (rollbackException is not OutOfMemoryException)
        {
            Log.ImportRollbackFailed(_logger, tableName, rollbackException);
        }
    }

    internal static string BuildImportFailureMessage(Exception exception, ImportFailureStage stage)
    {
        if (stage != ImportFailureStage.AfterCommit && ImportTargetDependencies.IsFailure(exception))
        {
            return ImportTargetDependencies.Message;
        }

        if (exception is ImportTableOwnershipException or ImportTargetPublishedElsewhereException)
        {
            return exception.Message;
        }

        if (exception is GeoServicesAuthenticationException auth)
        {
            return auth.Kind switch
            {
                GeoServicesAuthenticationFailureKind.CredentialExpired =>
                    $"{ImportCompatibilityCodes.GeoServicesTokenExpired}: ArcGIS credentials are expired. Provide a refreshed token or credential reference and retry.",
                GeoServicesAuthenticationFailureKind.CredentialDenied =>
                    $"{ImportCompatibilityCodes.GeoServicesAccessDenied}: ArcGIS rejected the supplied credentials. Verify access to the layer and retry.",
                _ =>
                    $"{ImportCompatibilityCodes.GeoServicesTokenRequired}: ArcGIS service requires authentication. Provide a token or credential reference and retry."
            };
        }

        if (exception is GeoservicesImportAbortedException aborted)
        {
            return $"{ImportCompatibilityCodes.GeoServicesImportAborted}: {aborted.Message}";
        }

        var step = stage switch
        {
            ImportFailureStage.DiscoveringLayer => "discovering source layer metadata",
            ImportFailureStage.CreatingTable => "creating the target table",
            ImportFailureStage.TransferringFeatures => "transferring source features",
            ImportFailureStage.Finalizing => "finalizing the imported table",
            ImportFailureStage.Committing => "committing the imported table",
            _ => "publishing the imported layer"
        };
        // A command-level ERROR acknowledges rejection. Session loss and PostgreSQL's
        // explicit unknown-completion states cannot establish the durable outcome.
        var databaseFailure = UnwrapDatabaseFailure(exception);
        var commitRejected = IsDefiniteCommitRejection(exception);
        var outcome = stage switch
        {
            ImportFailureStage.AfterCommit =>
                "Imported rows were already committed; check the target table and its publication before retrying.",
            // Cancellation-safe commit prevents caller cancellation from interrupting the round-trip,
            // but a connection failure can still hide a successful server-side commit.
            ImportFailureStage.Committing when !commitRejected =>
                "The commit outcome could not be confirmed; check the target table and its publication before retrying.",
            _ => "No imported data was committed, and any existing target table was left unchanged."
        };

        // A lost or broken session surfaces as an ObjectDisposedException/InvalidOperationException from
        // Npgsql that wraps the server's own error, so classify on the first database exception in the
        // chain rather than on the wrapper the cleanup path produced.
        return databaseFailure switch
        {
            PostgresException postgres when postgres.SqlState == PostgresErrorCodes.LockNotAvailable =>
                $"{ImportCompatibilityCodes.GeoServicesImportDatabaseError}: Another import or publish is currently using the target table while {step} "
                + $"(SQLSTATE {postgres.SqlState}). Wait for the other operation to finish and retry. {outcome}",
            PostgresException postgres when IsGeometryRejection(postgres) =>
                $"{ImportCompatibilityCodes.GeoServicesImportGeometryRejected}: The target database rejected a source geometry while {step} "
                + $"(SQLSTATE {postgres.SqlState}). Check that the layer's advertised geometry type and Z/M flags match the source coordinates. {outcome}",
            PostgresException postgres when IsDatabaseUnavailable(postgres.SqlState) =>
                $"{ImportCompatibilityCodes.GeoServicesImportDatabaseUnavailable}: The target database connection was lost or refused while {step} "
                + $"(SQLSTATE {postgres.SqlState}). {outcome}",
            PostgresException postgres =>
                $"{ImportCompatibilityCodes.GeoServicesImportDatabaseError}: The target database rejected the import while {step} "
                + $"(SQLSTATE {postgres.SqlState}). {outcome}",
            NpgsqlException or TimeoutException =>
                $"{ImportCompatibilityCodes.GeoServicesImportDatabaseUnavailable}: The target database connection failed while {step}. {outcome}",
            HttpRequestException { StatusCode: { } status } =>
                $"{ImportCompatibilityCodes.GeoServicesServiceError}: The ArcGIS service request failed with HTTP {(int)status} while {step}. {outcome}",
            HttpRequestException =>
                $"{ImportCompatibilityCodes.GeoServicesServiceError}: The ArcGIS service could not be reached while {step}. {outcome}",
            OperationCanceledException =>
                $"{ImportCompatibilityCodes.GeoServicesServiceError}: An ArcGIS service request timed out while {step}. {outcome}",
            _ =>
                $"{ImportCompatibilityCodes.GeoServicesImportFailed}: Import from ArcGIS service failed while {step}. {outcome}"
        };
    }

    private static bool IsDefiniteCommitRejection(Exception exception)
        => UnwrapDatabaseFailure(exception) is PostgresException postgresFailure
            && postgresFailure.InvariantSeverity == "ERROR"
            && !postgresFailure.SqlState.StartsWith("08", StringComparison.Ordinal)
            && postgresFailure.SqlState != "40003";

    internal static string DescribeFeatureInsertFailure(Exception exception)
        => UnwrapDatabaseFailure(exception) switch
        {
            PostgresException postgres when IsGeometryRejection(postgres) =>
                $"geometry rejected by the target database (SQLSTATE {postgres.SqlState})",
            PostgresException postgres =>
                $"value rejected by the target database (SQLSTATE {postgres.SqlState})",
            _ => "row could not be converted for insert"
        };

    private static Exception UnwrapDatabaseFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException or NpgsqlException)
            {
                return current;
            }
        }

        return exception;
    }

    // PostGIS reports malformed or dimensionally inconsistent geometry (for example "can not mix
    // dimensionality in a geometry", "Column has Z dimension but geometry does not") as XX000 or
    // 22023. The message is classified here and never forwarded.
    private static bool IsGeometryRejection(PostgresException exception)
        => exception.SqlState is "XX000" or "22023"
            && (exception.MessageText.Contains("geometry", StringComparison.OrdinalIgnoreCase)
                || exception.MessageText.Contains("dimension", StringComparison.OrdinalIgnoreCase));

    // Connection exception (08), insufficient resources (53) and operator intervention (57,
    // including a terminated session) mean the database could not run the import at all.
    private static bool IsDatabaseUnavailable(string sqlState)
        => sqlState.StartsWith("08", StringComparison.Ordinal)
            || sqlState.StartsWith("53", StringComparison.Ordinal)
            || sqlState.StartsWith("57", StringComparison.Ordinal);

    private static MigrationFidelityUnsupportedMetadataInput[] CollectUnsupportedMetadata(GeoservicesLayerInfo layerInfo)
        => layerInfo.SubtypesUnsupportedDetail is not { } detail
            ? []
            :
            [
                new MigrationFidelityUnsupportedMetadataInput
                {
                    Kind = "subtypes",
                    Subject = string.IsNullOrWhiteSpace(layerInfo.Name) ? "layer" : layerInfo.Name,
                    Detail = detail
                }
            ];

    private static MigrationFidelityTruncatedMetadataInput[] CollectTruncatedMetadata(GeoservicesLayerInfo layerInfo)
    {
        var items = new List<MigrationFidelityTruncatedMetadataInput>();
        foreach (var field in layerInfo.Fields)
        {
            if (field.DomainTruncated)
            {
                items.Add(new MigrationFidelityTruncatedMetadataInput
                {
                    Kind = "coded-value domain",
                    Subject = field.Name,
                    Name = field.TruncatedDomainName,
                    Cap = GeoServicesFieldDomainParser.CodedValueDomainCap
                });
            }
        }

        if (layerInfo.SubtypesTruncated)
        {
            items.Add(new MigrationFidelityTruncatedMetadataInput
            {
                Kind = "subtypes",
                Subject = string.IsNullOrWhiteSpace(layerInfo.Name) ? "layer" : layerInfo.Name,
                Cap = GeoServicesSubtypeParser.SubtypeCap
            });
        }

        if (layerInfo.AttributeRulesTruncated)
        {
            items.Add(new MigrationFidelityTruncatedMetadataInput
            {
                Kind = "attribute rules",
                Subject = string.IsNullOrWhiteSpace(layerInfo.Name) ? "layer" : layerInfo.Name,
                Cap = GeoServicesAttributeRuleParser.AttributeRuleCap
            });
        }

        return items.ToArray();
    }

    private static GeoservicesImportResult BuildReplacementRefusedResult(
        GeoservicesImportRequest request,
        GeoservicesLayerInfo layerInfo,
        int loadedFeatures,
        int failedFeatures,
        List<string> warnings,
        TimeSpan duration)
    {
        // The evaluator supplies the same records-lost difference a completed run would carry, so the
        // refusal is actionable from the persisted result rather than only from the message text.
        var fidelity = MigrationFidelityEvaluator.Evaluate(new MigrationFidelityEvaluationInput
        {
            LayerName = string.IsNullOrWhiteSpace(layerInfo.Name) ? request.TableName : layerInfo.Name,
            FailedFeatures = failedFeatures
        });

        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Replacement refused: {failedFeatures} of {loadedFeatures + failedFeatures} source record(s) failed to load, "
            + $"so the existing target table '{request.TableName}' was retained unchanged. Resolve the failing records and retry the import.");

        return GeoservicesImportResult.CreateFailure(
            request.TableName,
            request.ServiceUrl,
            request.LayerId,
            message,
            duration) with
        {
            FailedFeatures = failedFeatures,
            SourceLayerName = layerInfo.Name,
            ServiceName = request.ServiceName,
            Warnings = warnings,
            FidelityDifferences = fidelity.Differences
        };
    }

    private static GeoservicesImportResult BuildTargetUnavailableResult(
        GeoservicesImportRequest request,
        GeoservicesLayerInfo layerInfo,
        string message,
        TimeSpan duration)
        => GeoservicesImportResult.CreateFailure(
            request.TableName,
            request.ServiceUrl,
            request.LayerId,
            message,
            duration) with
        {
            SourceLayerName = layerInfo.Name,
            ServiceName = request.ServiceName
        };

    private async Task<BoundingBox?> TryQuerySourceExtentAsync(
        GeoservicesImportRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _restClient.QueryFeatureExtentAsync(
                request.ServiceUrl,
                request.LayerId,
                request.WhereClause,
                request.RequestTimeoutSeconds,
                request.MaxRetries,
                cancellationToken,
                request.Credentials).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUnreadableSourceFailure(ex, cancellationToken))
        {
            Log.SourceExtentUnavailable(_logger, request.TableName, ex);
            return null;
        }
    }

    private async Task<long?> TryCountSourceFeaturesAsync(
        GeoservicesImportRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _restClient.QueryFeatureCountAsync(
                request.ServiceUrl,
                request.LayerId,
                request.WhereClause,
                request.RequestTimeoutSeconds,
                request.MaxRetries,
                cancellationToken,
                request.Credentials).ConfigureAwait(false);
        }
        // Intentionally generic: an unreadable count is an evidence gap, not an import failure. The
        // fidelity verdict records it as unverified.
        catch (Exception ex) when (IsUnreadableSourceFailure(ex, cancellationToken))
        {
            Log.SourcePopulationUnavailable(_logger, request.TableName, ex);
            return null;
        }
    }

    private static bool IsUnreadableSourceFailure(Exception exception, CancellationToken cancellationToken)
        => exception is not OutOfMemoryException
            && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    private async Task<MigrationFidelitySourceSnapshotInput> CaptureSourceSnapshotAsync(
        GeoservicesImportRequest request,
        long[]? sourceObjectIds,
        long? countBeforeTransfer,
        CancellationToken cancellationToken)
    {
        if (sourceObjectIds is null)
        {
            return new MigrationFidelitySourceSnapshotInput
            {
                CountBeforeTransfer = countBeforeTransfer,
                CountAfterTransfer = await TryCountSourceFeaturesAsync(request, cancellationToken).ConfigureAwait(false)
            };
        }

        long[]? objectIdsAfterTransfer;
        try
        {
            objectIdsAfterTransfer = await _restClient.QueryObjectIdsAsync(
                request.ServiceUrl,
                request.LayerId,
                request.WhereClause,
                request.RequestTimeoutSeconds,
                request.MaxRetries,
                cancellationToken,
                request.Credentials).ConfigureAwait(false);
        }
        // Intentionally generic, as in TryCountSourceFeaturesAsync.
        catch (Exception ex) when (IsUnreadableSourceFailure(ex, cancellationToken))
        {
            Log.SourcePopulationUnavailable(_logger, request.TableName, ex);
            objectIdsAfterTransfer = null;
        }

        // Sorted in place and compared span by span, so no set is built over either list. The transfer
        // windows were cut from copies, so reordering the enumerated source list here is safe.
        var membershipChanged = false;
        if (objectIdsAfterTransfer is not null)
        {
            Array.Sort(sourceObjectIds);
            Array.Sort(objectIdsAfterTransfer);
            membershipChanged = !sourceObjectIds.AsSpan().SequenceEqual(objectIdsAfterTransfer);
        }

        return new MigrationFidelitySourceSnapshotInput
        {
            CountBeforeTransfer = sourceObjectIds.Length,
            CountAfterTransfer = objectIdsAfterTransfer?.Length,
            MembershipChanged = membershipChanged
        };
    }

    private async Task CreateTableAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName,
        GeoservicesLayerInfo layerInfo,
        int targetSrid,
        CancellationToken cancellationToken)
    {
        var createSql = BuildCreateTableSql(schemaName, tableName, layerInfo, targetSrid);
        await using var createCmd = connection.CreateCommand();
        createCmd.CommandText = createSql + ImportTableOwnership.MarkSql(schemaName, tableName);
        await createCmd.ExecuteNonQueryAsync(cancellationToken);

        Log.TableCreated(_logger, tableName);
    }

    private static string BuildCreateTableSql(string schemaName, string tableName, GeoservicesLayerInfo layerInfo, int targetSrid)
    {
        var columns = new List<string>
        {
            $"{FieldNames.ObjectId} BIGSERIAL PRIMARY KEY"
        };

        // Add attribute fields (objectid/geometry fields are handled separately above/below).
        // Reserved and colliding names are renamed so CREATE TABLE cannot fail with 42701.
        foreach (var column in GeoservicesImportColumns.Map(layerInfo).Columns)
        {
            var pgType = MapEsriTypeToPgType(column.Field.Type, column.Field.Length);
            columns.Add($"\"{column.ColumnName}\" {pgType}");
        }

        // Add geometry column if the layer has geometry
        if (!string.IsNullOrEmpty(layerInfo.GeometryType))
        {
            var pgGeomType = MapEsriGeometryType(layerInfo.GeometryType);
            columns.Add($"geom geometry({pgGeomType}{GetGeometryDimensionSuffix(layerInfo.HasZ, layerInfo.HasM)}, {targetSrid})");
        }

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"CREATE SCHEMA IF NOT EXISTS {SqlIdentifier.QuoteIdentifier(schemaName)};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"CREATE TABLE {SqlIdentifier.QuoteIdentifier(schemaName)}.{SqlIdentifier.QuoteIdentifier(tableName)} (");

        for (var i = 0; i < columns.Count; i++)
        {
            var suffix = i == columns.Count - 1 ? string.Empty : ",";
            sb.AppendLine(CultureInfo.InvariantCulture, $"    {columns[i]}{suffix}");
        }

        sb.AppendLine(");");
        return sb.ToString();
    }

    private static string MapEsriTypeToPgType(string esriType, int? length)
    {
        return esriType.ToPostgresType(length);
    }

    internal static string MapEsriGeometryType(string esriGeometryType, bool hasZ = false, bool hasM = false)
    {
        var geometryType = esriGeometryType.ToUpperInvariant() switch
        {
            "ESRIGEOMETRYPOINT" => "POINT",
            "ESRIGEOMETRYMULTIPOINT" => "MULTIPOINT",
            "ESRIGEOMETRYPOLYLINE" => "MULTILINESTRING",
            "ESRIGEOMETRYPOLYGON" => "MULTIPOLYGON",
            "ESRIGEOMETRYENVELOPE" => "POLYGON",
            _ => "GEOMETRY"
        };

        return geometryType + GetGeometryDimensionSuffix(hasZ, hasM);
    }

    private static string GetGeometryDimensionSuffix(bool hasZ, bool hasM)
        => hasZ && hasM ? "ZM" : hasZ ? "Z" : hasM ? "M" : string.Empty;

    private static string[]? IncludeObjectIdField(string[]? outputFields, string? objectIdField)
    {
        if (outputFields is not { Length: > 0 } ||
            objectIdField is null ||
            outputFields.Any(field => field.Trim() == "*" ||
                string.Equals(field.Trim(), objectIdField, StringComparison.OrdinalIgnoreCase)))
        {
            return outputFields;
        }

        return [.. outputFields, objectIdField];
    }

    private static GeoServicesSourceFeature[] FilterUnseenFeatures(
        GeoServicesSourceFeature[] features,
        GeoservicesLayerInfo layerInfo,
        HashSet<long> seenObjectIds,
        IReadOnlyCollection<long>? allowedObjectIds)
    {
        var objectIdField = layerInfo.Fields.FirstOrDefault(static field => field.IsObjectId)?.Name;
        if (objectIdField is null)
        {
            return features;
        }

        var newFeatures = new List<GeoServicesSourceFeature>(features.Length);
        var allowed = allowedObjectIds is null ? null : allowedObjectIds.ToHashSet();
        foreach (var feature in features)
        {
            if (!TryReadSourceObjectId(feature, objectIdField, out var objectId))
            {
                newFeatures.Add(feature);
                continue;
            }

            if ((allowed is null || allowed.Contains(objectId)) && seenObjectIds.Add(objectId))
            {
                newFeatures.Add(feature);
            }
        }

        return newFeatures.ToArray();
    }

    internal static int ResolveTargetSrid(int? requestedTargetSrid, GeoservicesLayerInfo layerInfo)
        => NormalizeGeoServicesWkid(requestedTargetSrid)
            ?? NormalizeGeoServicesWkid(layerInfo.SpatialReferenceWkid)
            ?? NormalizeGeoServicesWkid(layerInfo.Extent?.SpatialReferenceWkid)
            ?? 4326;

    internal static bool IsGeometryField(GeoservicesFieldInfo field)
        => field.Type.Equals("esriFieldTypeGeometry", StringComparison.OrdinalIgnoreCase);
    private static ValueTask JoinCommitAsync(
        ImportCommitParticipant? participant,
        ImportCommitScope scope,
        CancellationToken cancellationToken) => participant is null
            ? ValueTask.CompletedTask
            : participant(scope, cancellationToken);

}

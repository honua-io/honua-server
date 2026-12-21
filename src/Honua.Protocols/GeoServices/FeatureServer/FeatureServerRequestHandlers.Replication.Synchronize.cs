// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Core.Configuration;
using System.Collections.Immutable;
using Honua.Infrastructure.Licensing;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

// Behavior reference: Replication durability
// Uses IChangeTracker for monotonic generation counters and incremental delta extraction

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static async Task<IResult> HandleSynchronizeReplica(
        string serviceId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.synchronizeReplica");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var entitlementGate = RequireOfflineSyncEntitlement(context);
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        var unsupportedBackend = RequireReplicaPersistenceSupport(context);
        if (unsupportedBackend is not null)
        {
            return unsupportedBackend;
        }

        // An upload commits layer by layer, so the shorter query timeout must not cut it off between layers.
        var cancellationToken = GeoServicesRequestValueHelpers.GetRequestTimeoutCancellationToken(context);
        var serviceValidationResult = await ValidateReplicationServiceV2Async(serviceId, context, cancellationToken);
        if (serviceValidationResult.ErrorResult is not null)
        {
            return serviceValidationResult.ErrorResult!;
        }

        var service = serviceValidationResult.Service!;
        var snapshot = serviceValidationResult.Snapshot!;
        var writeAccessError = await RequireAnyServiceResourceWriteAccessBeforeBodyAsync(
            context,
            service,
            snapshot,
            cancellationToken);
        if (writeAccessError != null)
        {
            return writeAccessError;
        }

        var syncCapabilityError = RequireServiceSyncCapability(context, service);
        if (syncCapabilityError is not null)
        {
            return syncCapabilityError;
        }

        var replicaStore = context.RequestServices.GetRequiredService<IReplicaStore>();

        var (values, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (values == null)
        {
            if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid synchronizeReplica request",
                [readError ?? "Invalid request body."]);
        }

        var replicaId = GetValueString(values, "replicaID");
        if (string.IsNullOrWhiteSpace(replicaId))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "replicaID parameter is required");
        }

        activity?.SetTag("honua.replicaId", replicaId);

        var replica = await replicaStore.GetAsync(replicaId, cancellationToken);
        if (replica == null)
        {
            return StandardErrorHelpers.CreateNotFound(context,
                $"Replica '{replicaId}' not found.");
        }

        if (!string.Equals(replica.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase))
        {
            return ReplicaNotFound(context, replicaId);
        }

        if (!IsReplicaOwnerOrAdmin(context, replica.OwnerId))
        {
            return ReplicaNotFound(context, replicaId);
        }

        var replicaAccess = await ResolveReplicaLayerAccessAsync(context, service, snapshot, AccessScope.Write, cancellationToken).ConfigureAwait(false);

        if (!TryResolveReplicaLayersV2(context, service, snapshot, replica, replicaAccess, out var replicaLayers, out var replicaLayerError))
        {
            return replicaLayerError ?? ReplicaNotFound(context, replicaId);
        }

        if (RefuseReassignedReplicaLayers(context, replica, replicaLayers) is { } reassignedLayerError)
        {
            return reassignedLayerError;
        }

        var synchronizeRbacError = await RequireReplicaWriteAccessV2Async(
            context,
            service,
            replicaLayers,
            cancellationToken);
        if (synchronizeRbacError != null)
        {
            return synchronizeRbacError;
        }

        var syncDirection = NormalizeSyncDirection(GetValueString(values, "syncDirection"));
        if (syncDirection is null)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid syncDirection parameter. Allowed values are 'download', 'upload', or 'bidirectional'.");
        }

        var editsJson = GetValueString(values, "edits");
        // "upload" and "bidirectional" carry client edits to apply; "download" and "bidirectional" return
        // a server-to-client delta. The default (download) delivers the delta only.
        var isUploadDirection = syncDirection is "upload" or "bidirectional";
        var isDownloadDirection = syncDirection is "download" or "bidirectional";

        // A download returns feature data, so it needs Query access on every replica layer, as extractChanges
        // and createReplica do; write access alone must not read the layers.
        if (isDownloadDirection)
        {
            var queryAccess = await ResolveReplicaLayerAccessAsync(context, service, snapshot, AccessScope.Read, cancellationToken).ConfigureAwait(false);
            // codeql[cs/linq/missed-select]: returns the first layer access error and does not evaluate the remaining layers
            foreach (var layer in replicaLayers)
            {
                var queryAccessError = queryAccess.RequireAccess(layer.Resource);
                if (queryAccessError is not null)
                {
                    return queryAccessError;
                }
            }
        }

        // GSR sync protocol: the client echoes the server generation it actually
        // received (replicaServerGen, from the preceding extractChanges serverGen).
        // Honoring it prevents the download cursor from jumping over edits committed
        // between the client's extractChanges call and this acknowledgment, which
        // would silently never be delivered to the replica.
        long? acknowledgedServerGen = null;
        var replicaServerGenRaw = GetValueString(values, "replicaServerGen");
        if (!string.IsNullOrWhiteSpace(replicaServerGenRaw))
        {
            if (!long.TryParse(
                    replicaServerGenRaw.Trim(),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsedServerGen) ||
                parsedServerGen < 0)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "replicaServerGen must be a non-negative integer.");
            }

            acknowledgedServerGen = parsedServerGen;
        }

        // Defaults to true so a client that omits rollbackOnFailure gets atomic per-layer apply;
        // best-effort per-row apply is opt-in via explicit rollbackOnFailure=false.
        if (!TryParseBoolValue(values, "rollbackOnFailure", true, out var rollbackOnFailure, out var rollbackError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid rollbackOnFailure parameter",
                [rollbackError ?? "rollbackOnFailure must be a boolean value."]);
        }

        // GSR sync parameter: returnIdsForAdds=true returns the object ids and global ids the server
        // assigned to uploaded adds, so the client can map its local rows to the created rows.
        if (!TryParseBoolValue(values, "returnIdsForAdds", false, out var returnIdsForAdds, out var returnIdsForAddsError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid returnIdsForAdds parameter",
                [returnIdsForAddsError ?? "returnIdsForAdds must be a boolean value."]);
        }

        // Honua extension parameter: conflictHandling selects what happens to an uploaded edit
        // that collides with a concurrent server edit. `lastWriteWins` (the default, and the historical
        // behavior) still commits the client edit and records the conflict as advisory review evidence;
        // `manualReview` withholds the conflicting edit so the durable conflict record is the only
        // carrier of the client intent until an operator resolves it. Both modes require a provider that
        // can persist conflicts; without one the canonical sync service falls back to last-write-wins.
        if (!TryParseConflictHandling(values, out var lastWriteWins, out var conflictHandlingError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid conflictHandling parameter",
                [conflictHandlingError!]);
        }

        var changeTracker = context.RequestServices.GetRequiredService<IChangeTracker>();

        SynchronizeReplicaConflict[]? conflicts = null;
        int? appliedAdds = null;
        int? appliedUpdates = null;
        int? appliedDeletes = null;
        ServiceLayerEditResult[]? addEditResults = null;

        // Upload/bidirectional sync with edits is applied through the canonical replica-sync
        // pipeline: it detects server-side conflicts against the replica's base generation, applies
        // non-conflicting edits via the shared edit pipeline, and writes durable conflict records
        // when supported. Download-only syncs and empty uploads skip the pipeline entirely.
        long uploadServerGen = 0;
        var didUpload = false;
        var uploadReplayed = false;
        if (isUploadDirection && !string.IsNullOrWhiteSpace(editsJson))
        {
            if (!TryParseSynchronizeReplicaEdits(editsJson!, replicaLayers, out var layerEdits, out var parseError))
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid edits parameter", [parseError!]);
            }

            // Retry safety: a field client that times out re-sends the identical upload, and the
            // retry passes the cursor compare-and-set below because it reads the cursor the first attempt
            // committed, so its adds were inserted a second time. Each applied upload is recorded under
            // the client's key (Idempotency-Key header or GSR editsUploadID) or, without one, under a
            // fingerprint of its inputs, and a retry replays the recorded outcome instead of re-applying.
            // A fingerprint key includes the replica's upload cursor, so a retry finds the record written
            // for the cursor the first attempt committed, while the same edits deliberately sent again after
            // another upload get a fresh key. An in-flight duplicate is held off by a reservation and gets
            // 409 rather than racing the first attempt. Every upload that committed rows is recorded, a
            // partially failed one included, so a retry never applies committed rows a second time.
            DistributedReplicaUploadIdempotencyStore? uploadStore = null;
            ReplicaUploadIdempotencyScope? uploadScope = null;
            string? uploadFingerprint = null;
            string? uploadReservation = null;
            var keylessUpload = false;
            ReplicaUploadRecord? replayedUpload = null;
            if (!layerEdits.IsDefaultOrEmpty)
            {
                if (!TryResolveReplicaUploadKey(context, values, out var explicitUploadKey, out var uploadKeyError))
                {
                    return StandardErrorHelpers.CreateBadRequest(context,
                        "Invalid synchronizeReplica request",
                        [uploadKeyError!]);
                }

                if (IdempotencyCaller.Resolve(context) is not { } uploadCaller)
                {
                    return StandardErrorHelpers.CreateBadRequest(context,
                        "Invalid synchronizeReplica request",
                        [IdempotencyCaller.UnbindableCallerMessage]);
                }

                uploadStore = context.RequestServices.GetRequiredService<DistributedReplicaUploadIdempotencyStore>();
                uploadFingerprint = ComputeReplicaUploadFingerprint(syncDirection, rollbackOnFailure, lastWriteWins, editsJson!);
                keylessUpload = explicitUploadKey is null;
                // The replica's stored service id, not the route value: service lookup is case-insensitive,
                // so path casing must not fork the key.
                var scope = new ReplicaUploadIdempotencyScope(
                    replica.ServiceId,
                    replicaId,
                    uploadCaller,
                    keylessUpload
                        ? FingerprintUploadKey(uploadFingerprint, replica.UploadBaseGeneration)
                        : "key:" + explicitUploadKey);
                uploadScope = scope;

                var recordedUpload = await uploadStore.TryGetAsync(scope, cancellationToken);
                if (recordedUpload is not null)
                {
                    if (!string.Equals(recordedUpload.Fingerprint, uploadFingerprint, StringComparison.Ordinal))
                    {
                        return StandardErrorHelpers.CreateBadRequest(context,
                            "Invalid synchronizeReplica request",
                            ["The upload key was already used for a different upload. Send new edits with a new key."]);
                    }

                    replayedUpload = recordedUpload;
                }
                else
                {
                    uploadReservation = await uploadStore.TryReserveAsync(scope, cancellationToken);
                    if (uploadReservation is null)
                    {
                        return StandardErrorHelpers.CreateConflict(context,
                            $"An identical synchronizeReplica upload for replica '{replicaId}' is still being applied. Retry after it completes.");
                    }
                }
            }

            if (replayedUpload is not null)
            {
                activity?.SetTag("honua.sync.upload_replayed", true);
                appliedAdds = replayedUpload.AppliedAdds;
                appliedUpdates = replayedUpload.AppliedUpdates;
                appliedDeletes = replayedUpload.AppliedDeletes;
                conflicts = replayedUpload.Conflicts;
                if (returnIdsForAdds)
                {
                    addEditResults = replayedUpload.AddResults ?? [];
                }

                // The download half of a replay is assembled fresh from the live change log, so it must be
                // acknowledged at the live generation; the recorded upload generation would make the client
                // receive everything committed since then a second time. Never move a cursor backwards.
                uploadServerGen = Math.Max(
                    await changeTracker.GetCurrentGenerationAsync(cancellationToken),
                    Math.Max(replayedUpload.ServerGeneration, replica.LastSyncGeneration));
                didUpload = true;
                uploadReplayed = true;
            }

            if (!layerEdits.IsDefaultOrEmpty && replayedUpload is null)
            {
                if (await CheckReplicaUploadCompactionAsync(context, replica, cancellationToken) is { } compactionConflict)
                {
                    await ReleaseReplicaUploadReservationAsync(uploadStore, uploadScope, uploadReservation);
                    return compactionConflict;
                }

                ReplicaLayerReceiptTracker? receiptTracker = null;
                try
                {
                    var editLimits = context.RequestServices
                        .GetRequiredService<Microsoft.Extensions.Options.IOptions<Honua.Core.Configuration.LimitsOptions>>()
                        .Value.Edits;
                    var limitError = ValidateUploadEditLimits(layerEdits, editLimits);
                    if (limitError is not null)
                    {
                        await ReleaseReplicaUploadReservationAsync(uploadStore, uploadScope, uploadReservation);
                        return StandardErrorHelpers.CreateBadRequest(context, limitError);
                    }

                    var editsHandler = context.RequestServices.GetRequiredService<FeatureServerEditsHandler>();
                    var syncService = context.RequestServices.GetRequiredService<ReplicaSyncService>();
                    var applier = new FeatureServerReplicaEditApplier(editsHandler, editLimits);
                    var serverStateCapturer = CreateReplicaServerStateCapturer(context, replicaLayers);
                    var uploadRequest = new ReplicaSyncRequest(
                        ReplicaId: replicaId,
                        ServiceId: serviceId,
                        Direction: string.Equals(syncDirection, "upload", StringComparison.OrdinalIgnoreCase)
                            ? ReplicaSyncDirection.Upload
                            : ReplicaSyncDirection.Bidirectional,
                        BaseGeneration: replica.LastSyncGeneration,
                        LayerEdits: layerEdits,
                        LastWriteWins: lastWriteWins,
                        SyncOperationId: context.TraceIdentifier,
                        RollbackOnFailure: rollbackOnFailure);
                    var layerReceipts = await ReplicaUploadLayerReceipts.LoadAsync(
                        uploadStore!,
                        new ReplicaUploadLayerReceiptScope(uploadScope!.Value, replica.UploadBaseGeneration, uploadRequest),
                        cancellationToken);
                    receiptTracker = new ReplicaLayerReceiptTracker(applier, layerReceipts);
                    applier.ReceiptTracker = receiptTracker;
                    var syncRequest = uploadRequest with { LayerEdits = layerReceipts.Unrecorded(layerEdits) };

                    var serviceReport = await syncService.ApplyUploadAsync(
                        syncRequest,
                        applier,
                        serverStateCapturer,
                        FeatureServerReplicaClientStateSerializer.Instance,
                        cancellationToken);
                    var report = CombineWithRecordedLayers(serviceReport, layerReceipts.Recorded);
                    var serverConflictStates = report.ServerStates
                        ?? new Dictionary<(int PublicLayerId, long ObjectId), string>();

                    conflicts = MapSyncConflicts(report.Conflicts);

                    // Attach the client (uploaded) and pre-apply server state snapshots to the durable
                    // conflict records the sync service wrote, so the operator conflict-review API can
                    // render the field/geometry comparison.
                    //
                    // This runs BEFORE the batch-failure return. With rollbackOnFailure=false an
                    // unrelated row can fail while a conflicting edit commits, and under manualReview the
                    // conflicting edit is withheld deliberately — in both cases report.Success can be false
                    // while durable conflicts exist. Returning first left those records with no envelopes,
                    // so every later acceptClient/keepServer resolved to NotApplicable and the recorded
                    // client intent became unresolvable.
                    if (!report.Conflicts.IsDefaultOrEmpty)
                    {
                        var conflictRepository = context.RequestServices.GetRequiredService<IReplicaConflictRepository>();
                        // Uncancellable: the conflicts are already durable at this point, and under
                        // manualReview the record is the ONLY copy of the withheld client edit. A client
                        // disconnect here left the record with no client-state envelope, so after the
                        // settle window acceptClient had nothing to apply and the edit was permanently
                        // unresolvable.
                        var refinedTypes = await AttachConflictStatesAsync(
                            conflictRepository, report.Conflicts, layerEdits, serverConflictStates, CancellationToken.None);

                        // Mirror the refined classification onto the transient synchronize response so the
                        // wire hint matches the durable conflict record the review API returns.
                        if (conflicts is not null && refinedTypes.Count > 0)
                        {
                            // Keyed by request slot: several occurrences of the same object can refine
                            // differently (one geometry-only, another attribute-changing), and collapsing
                            // them by object id gave every wire conflict one type while the durable records
                            // were refined individually.
                            foreach (var wireConflict in conflicts.Where(
                                c => refinedTypes.ContainsKey((c.LayerId, c.EditIndex))))
                            {
                                wireConflict.ConflictType = (int)refinedTypes[(wireConflict.LayerId, wireConflict.EditIndex)];
                            }
                        }
                    }

                    if (!report.Success)
                    {
                        // Every layer that committed rows holds its own receipt, so the upload key is freed: a retry
                        // replays each layer whose edits are unchanged and re-attempts the others.
                        await ReleaseReplicaUploadReservationAsync(uploadStore, uploadScope, uploadReservation);
                        return StandardErrorHelpers.CreateBadRequest(
                            context,
                            "Uploaded replica edits failed to apply.",
                            DescribeUploadFailure(report));
                    }

                    // Record the applied upload before the cursor compare-and-set below: the edits are
                    // committed whether or not this request's cursor update wins, so a retry must replay them
                    // rather than apply them again. Uncancellable for the same reason.
                    var uploadRecord = new ReplicaUploadRecord
                    {
                        Fingerprint = uploadFingerprint!,
                        AppliedAdds = report.AppliedAdds,
                        AppliedUpdates = report.AppliedUpdates,
                        AppliedDeletes = report.AppliedDeletes,
                        AddResults = CombineAddResults(applier, layerReceipts.Recorded),
                        Conflicts = conflicts,
                        ServerGeneration = report.ServerGeneration
                    };
                    await RecordReplicaUploadAsync(uploadStore, uploadScope, uploadReservation, uploadRecord);

                    // A keyless retry that arrives after the cursor update commits reads the advanced upload
                    // cursor, so the record is also written under the fingerprint key for that cursor.
                    if (keylessUpload && uploadScope is { } committedScope && report.ServerGeneration != replica.UploadBaseGeneration)
                    {
                        await RecordReplicaUploadAsync(
                            uploadStore,
                            committedScope with { UploadKey = FingerprintUploadKey(uploadFingerprint!, report.ServerGeneration) },
                            uploadReservation,
                            uploadRecord);
                    }

                    appliedAdds = report.AppliedAdds;
                    appliedUpdates = report.AppliedUpdates;
                    appliedDeletes = report.AppliedDeletes;
                    if (returnIdsForAdds)
                    {
                        addEditResults = uploadRecord.AddResults;
                    }
                    uploadServerGen = report.ServerGeneration;
                    didUpload = true;
                }
                catch
                {
                    if (receiptTracker is not { HasUnrecordedDispatch: true })
                    {
                        await ReleaseReplicaUploadReservationAsync(uploadStore, uploadScope, uploadReservation);
                    }

                    throw;
                }
            }
        }

        // Capture the upload checkpoint separately from the acknowledged download cursor.
        // Upload-only calls have delivered no server changes, so they cannot advance that cursor.
        long currentGen = didUpload
            ? uploadServerGen
            : await changeTracker.GetCurrentGenerationAsync(cancellationToken);

        // Download / bidirectional sync: assemble the server-to-client delta and deliver it in the
        // response. Without it the download direction would return success with no edits and never advance
        // the serverGen, so server-side changes committed after createReplica would never be delivered.
        // The delta is assembled with the same change-tracking engine extractChanges uses. The "since"
        // cursor is the generation the client says it already holds (replicaServerGen, the serverGen from
        // its preceding extractChanges/createReplica) when supplied, otherwise the replica's recorded
        // last-sync generation. Durable upload provenance excludes changes already known to this replica
        // without skipping other clients' intervening changes.
        LayerChanges[]? downloadEdits = null;
        ReplicaInfoLayerServerGeneration[]? downloadLayerServerGens = null;
        var downloadThroughGen = currentGen;
        var downloadExceededTransferLimit = false;
        var downloadFullResync = false;
        if (isDownloadDirection)
        {
            // The download lower bound is the generation the client already holds (replicaServerGen,
            // from its preceding extractChanges/createReplica) when supplied, otherwise the replica's
            // recorded last-sync generation. The upper bound is always the current (post-upload)
            // generation so the delta window is (downloadSinceGen, currentGen] — covering every
            // server-side change including edits committed by other clients during the upload window
            // (BH5-015). A previous cap at preUploadGen permanently excluded those concurrent edits,
            // because the cursor was then advanced to uploadServerGen (BH2-012), making them
            // undeliverable to this replica forever. The change tracker excludes this replica's own
            // committed edits before collapsing the remaining per-object history.
            (var downloadSinceGen, downloadFullResync) = await ResolveCompactedDownloadStartAsync(changeTracker,
                acknowledgedServerGen is { } acknowledged ? Math.Min(acknowledged, currentGen) : replica.LastSyncGeneration, cancellationToken);

            // A backlog larger than Limits:Replica:MaxChangesPerLayer is delivered in consecutive
            // generation windows: the cursor advances to the generation this delivery reached and the
            // response sets exceededTransferLimit, so a busy replica always makes progress instead of
            // failing every download.
            var (delivery, deltaError) = await AssembleReplicaDeliveryAsync(
                context,
                downloadFullResync ? null : replicaId,
                downloadSinceGen,
                currentGen,
                replicaLayers,
                DeserializeReplicaScope(replica.ScopeDefinition),
                ReplicaChangeSelection.All,
                returnIdsOnly: false,
                cancellationToken);
            if (deltaError is not null)
            {
                return deltaError;
            }

            downloadEdits = delivery!.LegacyLayerChanges;
            downloadThroughGen = delivery.ThroughGeneration;
            downloadExceededTransferLimit = delivery.ExceededTransferLimit;
            downloadLayerServerGens = BuildLayerServerGens(
                replicaLayers.Select(static layer => layer.PublicLayerId),
                delivery.ThroughGeneration);
        }

        var updated = replica with
        {
            LastSyncTime = DateTimeOffset.UtcNow,
            LastSyncGeneration = isDownloadDirection
                ? ClampDownloadWatermark(replica.LastSyncGeneration, downloadThroughGen)
                : replica.LastSyncGeneration,
            // A replayed upload applied nothing, so it keeps the upload cursor its fingerprint record is keyed to.
            UploadBaseGeneration = didUpload && !uploadReplayed ? currentGen : replica.UploadBaseGeneration
        };

        // Compare-and-set against the cursors read at the top of the handler: a concurrent
        // synchronizeReplica of the same replica (retrying mobile clients) that committed first
        // wins, and this request is rejected instead of regressing the winner's cursor — which
        // would make the replica re-download its own uploaded edits or skip server changes.
        var syncStateUpdated = await replicaStore.TrySetSyncStateAsync(
            updated,
            replica.LastSyncGeneration,
            replica.UploadBaseGeneration,
            cancellationToken: cancellationToken);
        if (!syncStateUpdated)
        {
            return StandardErrorHelpers.CreateConflict(
                context,
                $"Replica '{replicaId}' was synchronized by a concurrent request. Re-run extractChanges and retry the synchronization from the new server generation.");
        }

        var isPerLayer = string.Equals(replica.SyncModel, "perLayer", StringComparison.OrdinalIgnoreCase);
        var response = new SynchronizeReplicaResponse
        {
            Success = true,
            ReplicaId = replicaId,
            SyncDirection = syncDirection,
            ServerGen = isPerLayer ? null : updated.LastSyncGeneration,
            Edits = downloadEdits,
            LayerServerGens = isPerLayer
                ? (downloadLayerServerGens ?? BuildLayerServerGens(
                    replicaLayers.Select(static layer => layer.PublicLayerId),
                    updated.LastSyncGeneration))
                : null,
            AppliedAdds = appliedAdds,
            AppliedUpdates = appliedUpdates,
            AppliedDeletes = appliedDeletes,
            EditResults = addEditResults,
            Conflicts = conflicts,
            ExceededTransferLimit = downloadExceededTransferLimit ? true : null,
            FullResyncRequired = downloadFullResync ? true : null
        };

        return Results.Json(response, FeatureServerJsonContext.Default.SynchronizeReplicaResponse, contentType: "application/json");
    }
}

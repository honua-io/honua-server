// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Exceptions;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Collaboration;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataBatchHandler
{
    private async Task<ImmutableArray<ODataBatchResponseItem>> ProcessAtomicGroupAsync(
        HttpContext context,
        ImmutableArray<ODataBatchRequestItem> requests,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        var responses = new List<ODataBatchResponseItem>();
        var rollback = false;
        var createRequests = new Dictionary<int, List<(string requestId, Feature feature, bool geometryChanged)>>();
        var updateRequests = new Dictionary<int, List<(string requestId, long objectId, Feature feature, bool geometryChanged)>>();
        var deleteRequests = new Dictionary<int, List<(string requestId, long objectId, Feature existingFeature)>>();
        var preconditionsByLayer = new Dictionary<int, List<FeatureEditPrecondition>>();
        var preparedFeatures = new Dictionary<(int LayerId, long ObjectId), Feature?>();
        var stagedUpdates = new Dictionary<(int LayerId, long ObjectId), Feature>();
        var writeLayerIds = new HashSet<int>();
        var layerCache = new Dictionary<(int layerId, string normalizedMethod), ODataBatchLayerContext>();
        var layerMetaCache = new Dictionary<int, ODataBatchLayerContext>();
        var contentIdState = new AtomicContentIdState();
        var contentIdContext = new AtomicContentIdContext
        {
            HttpContext = context,
            State = contentIdState,
            CreateRequests = createRequests,
            LayerCache = layerCache,
            LayerMetaCache = layerMetaCache
        };

        foreach (var request in requests)
        {
            try
            {
                var (prefixHandled, prefixError) = await TryHandleAtomicRequestPrefixAsync(contentIdContext, request, cancellationToken).ConfigureAwait(false);
                if (prefixHandled)
                {
                    if (prefixError is not null) { responses.Add(prefixError); rollback = true; }
                    continue;
                }

                if (!TryNormalizeClientBatchTargetUrl(request.Url, out var normalizedUrl, out var urlError))
                {
                    responses.Add(CreateErrorResponse(
                        request.Id,
                        400,
                        "InvalidRequest",
                        urlError ?? "Invalid batch request URL."));
                    rollback = true;
                    continue;
                }

                var parsed = ParseUrl(normalizedUrl);
                if (parsed.Kind is not ODataResourceKind.Feature && parsed.Kind is not ODataResourceKind.Features)
                {
                    responses.Add(CreateErrorResponse(
                        request.Id,
                        400,
                        "InvalidRequest",
                        $"Unsupported OData resource '{request.Url}'."));
                    rollback = true;
                    continue;
                }

                if (parsed.Tail != ODataPathTailKind.None &&
                    !request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
                {
                    responses.Add(CreateErrorResponse(
                        request.Id,
                        405,
                        "MethodNotAllowed",
                        "Only GET is supported for $ref and $value requests."));
                    rollback = true;
                    continue;
                }

                var layerId = parsed.LayerId;
                if (!layerId.HasValue && request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase) && request.Body != null)
                {
                    if (!ODataFeaturePayloadParser.TryParse(request.Body, out var payload, out var payloadError))
                    {
                        responses.Add(CreateErrorResponse(request.Id, 400, "InvalidRequest", payloadError ?? "Invalid request body."));
                        rollback = true;
                        continue;
                    }

                    if (payload.LayerId.HasValue)
                    {
                        layerId = payload.LayerId;
                    }
                }

                if (!layerId.HasValue)
                {
                    responses.Add(CreateErrorResponse(request.Id, 400, "InvalidRequest", "LayerId is required for feature operations."));
                    rollback = true;
                    continue;
                }
                var objectId = parsed.ObjectId;
                // BH7-012: look up by (layerId, normalizedMethod) so each distinct operation
                // on the same layer is authorized independently. The first POST-Insert is cached
                // under ("POST"); a later DELETE-Delete on the same layer does NOT hit the cache
                // and instead calls ResolveBatchLayerContextAsync with "DELETE" so
                // MapMethodToOperation / RequireResourceDataEditorAsync runs again.
                var normalizedMethod = request.Method.ToUpperInvariant();
                if (!layerCache.TryGetValue((layerId.Value, normalizedMethod), out var layer))
                {
                    var resolvedLayer = await ResolveBatchLayerContextAsync(
                        context,
                        request.Id,
                        layerId.Value,
                        request.Method,
                        cancellationToken).ConfigureAwait(false);
                    if (resolvedLayer.Error != null || resolvedLayer.Layer == null)
                    {
                        responses.Add(resolvedLayer.Error ?? CreateErrorResponse(
                            request.Id,
                            404,
                            "ResourceNotFound",
                            $"Layer {layerId.Value} not found."));
                        rollback = true;
                        continue;
                    }

                    layer = resolvedLayer.Layer;
                    layerCache[(layerId.Value, normalizedMethod)] = layer;
                    // Also populate the metadata cache for the write-execution phase keyed by canonical StorageLayerId.
                    layerMetaCache.TryAdd(layer.StorageLayerId, layer);
                }

                switch (normalizedMethod)
                {
                    case "GET":
                        rollback = true;
                        responses.Add(CreateErrorResponse(
                            request.Id,
                            400,
                            "InvalidRequest",
                            "Atomicity groups do not support GET requests."));
                        break;

                    case "POST":
                        {
                            if (request.Body == null)
                            {
                                responses.Add(CreateErrorResponse(
                                    request.Id,
                                    400,
                                    "InvalidRequest",
                                    "Request body is required for POST operations."));
                                rollback = true;
                                break;
                            }

                            Feature parsedFeature;
                            // Parse the body once to capture the request-intent geometry flag
                            // before CreateFeatureFromBodyAsync re-parses internally; the flag
                            // tracks whether the originating body specified a Geometry property
                            // (rather than the post-merge feature's WKB), so the outbox payload's
                            // GeometryChanged matches the inline publish path's contract.
                            var requestGeometryChanged = TryGetGeometrySpecified(request.Body);
                            try
                            {
                                parsedFeature = await CreateFeatureFromBodyAsync(request.Body, layer, cancellationToken: cancellationToken);
                            }
                            catch (ArgumentException)
                            {
                                responses.Add(CreateErrorResponse(request.Id, 400, "InvalidRequest", "Invalid request data."));
                                rollback = true;
                                break;
                            }

                            var createValidation = await BuildValidatedEditBatchAsync(
                                layer.Resource,
                                CreateEditRequestFromFeature(ODataOperation.Create, parsedFeature),
                                rollbackOnFailure: true,
                                cancellationToken);
                            if (createValidation.ErrorMessage != null ||
                                createValidation.Batch == null ||
                                createValidation.Batch.Value.Creates.IsDefaultOrEmpty)
                            {
                                responses.Add(CreateErrorResponse(
                                    request.Id,
                                    400,
                                    "InvalidRequest",
                                    createValidation.ErrorMessage ?? "Invalid request data."));
                                rollback = true;
                                break;
                            }

                            var feature = createValidation.Batch.Value.Creates[0];
                            var canonicalLayerId = layer.StorageLayerId;
                            if (!createRequests.TryGetValue(canonicalLayerId, out var createList))
                            {
                                createList = new List<(string requestId, Feature feature, bool geometryChanged)>();
                                createRequests[canonicalLayerId] = createList;
                            }

                            createList.Add((request.Id, feature, requestGeometryChanged));
                            contentIdState.RecordCreate(request.Id, (canonicalLayerId, layer.PublicLayerId, createList.Count - 1));
                            writeLayerIds.Add(canonicalLayerId);
                            break;
                        }

                    case "PATCH":
                    case "PUT":
                        {
                            var isPatch = request.Method.Equals("PATCH", StringComparison.OrdinalIgnoreCase);
                            if (!objectId.HasValue)
                            {
                                responses.Add(CreateErrorResponse(
                                    request.Id,
                                    400,
                                    "InvalidRequest",
                                    "ObjectId is required for update operations."));
                                rollback = true;
                                break;
                            }

                            if (request.Body == null)
                            {
                                responses.Add(CreateErrorResponse(
                                    request.Id,
                                    400,
                                    "InvalidRequest",
                                    "Request body is required for update operations."));
                                rollback = true;
                                break;
                            }

                            var canonicalLayerId = layer.StorageLayerId;
                            var target = (canonicalLayerId, objectId.Value);
                            var snapshot = await ReadMutationSnapshotAsync(
                                new BatchMutationRead(layer, objectId.Value, request, preparedFeatures), cancellationToken);
                            if (snapshot.Error is not null)
                            {
                                responses.Add(snapshot.Error);
                                rollback = true;
                                break;
                            }
                            var existing = snapshot.Existing;
                            var isFirstMutation = snapshot.IsFirstMutation;

                            if (await EvaluateBatchFeatureLockAsync(
                                    context, layer, objectId.Value, isPatch ? "patch" : "update", cancellationToken)
                                    .ConfigureAwait(false) is { } lockConflict)
                            {
                                responses.Add(CreateErrorResponse(request.Id, 423, "Locked", lockConflict));
                                rollback = true;
                                break;
                            }

                            if (!isPatch && await DescribeMissingReplaceFieldsAsync(context, layer.Resource, request.Body)
                                    .ConfigureAwait(false) is { } missingFields)
                            {
                                responses.Add(CreateErrorResponse(request.Id, 400, "InvalidRequest", missingFields));
                                rollback = true;
                                break;
                            }

                            Feature? mergeExisting = isPatch ? existing : null;

                            Feature parsedFeature;
                            // PATCH preserves existing geometry when the body omits Geometry,
                            // so the request-intent flag from the body is the right signal.
                            // PUT (replace) re-sets geometry to whatever the body carries (or
                            // null if absent); a body-less PUT therefore clears any existing
                            // geometry, so flag the change when the request body specified
                            // Geometry OR the existing row already had geometry that PUT will
                            // overwrite. Reading the merged feature's WKB would over-report
                            // PATCH attribute-only updates because the merge preserves the
                            // prior WKB.
                            var requestGeometryChanged = TryGetGeometrySpecified(request.Body)
                                || (!isPatch && existing.Geometry is { Length: > 0 });
                            try
                            {
                                parsedFeature = await CreateFeatureFromBodyAsync(
                                    request.Body,
                                    layer,
                                    objectId.Value,
                                    mergeExisting,
                                    cancellationToken: cancellationToken);
                            }
                            catch (ArgumentException)
                            {
                                responses.Add(CreateErrorResponse(request.Id, 400, "InvalidRequest", "Invalid request data."));
                                rollback = true;
                                break;
                            }

                            var updateValidation = await BuildValidatedEditBatchAsync(
                                layer.Resource,
                                CreateMutationEditRequest(request, parsedFeature, objectId.Value),
                                rollbackOnFailure: true,
                                cancellationToken);
                            if (updateValidation.ErrorMessage != null ||
                                updateValidation.Batch == null ||
                                updateValidation.Batch.Value.Updates.IsDefaultOrEmpty)
                            {
                                responses.Add(CreateErrorResponse(
                                    request.Id,
                                    400,
                                    "InvalidRequest",
                                    updateValidation.ErrorMessage ?? "Invalid request data."));
                                rollback = true;
                                break;
                            }

                            var feature = updateValidation.Batch.Value.Updates[0];
                            if (!updateRequests.TryGetValue(canonicalLayerId, out var updateList))
                            {
                                updateList = new List<(string requestId, long objectId, Feature feature, bool geometryChanged)>();
                                updateRequests[canonicalLayerId] = updateList;
                            }

                            var stagedFeature = isPatch && stagedUpdates.TryGetValue(target, out var priorUpdate)
                                ? MergeCumulativeUpdate(priorUpdate, feature)
                                : feature;
                            updateList.Add((request.Id, objectId.Value, stagedFeature, requestGeometryChanged));
                            stagedUpdates[target] = stagedFeature;
                            preparedFeatures[target] = isPatch ? MergePreparedSnapshot(existing, feature) : feature;
                            // Only the first mutation depends on the external read snapshot.
                            // Earlier writes hold the row lock until this atomic group commits;
                            // later conditions were validated against their prepared results.
                            if (isFirstMutation)
                            {
                                RegisterPrecondition(preconditionsByLayer, canonicalLayerId, objectId.Value, ConditionsOf(request), existing, requireSnapshot: isPatch);
                            }
                            writeLayerIds.Add(canonicalLayerId);
                            break;
                        }

                    case "DELETE":
                        {
                            if (!objectId.HasValue)
                            {
                                responses.Add(CreateErrorResponse(
                                    request.Id,
                                    400,
                                    "InvalidRequest",
                                    "ObjectId is required for delete operations."));
                                rollback = true;
                                break;
                            }

                            var canonicalLayerId = layer.StorageLayerId;
                            var target = (canonicalLayerId, objectId.Value);
                            var snapshot = await ReadMutationSnapshotAsync(
                                new BatchMutationRead(layer, objectId.Value, request, preparedFeatures), cancellationToken);
                            if (snapshot.Error is not null)
                            {
                                responses.Add(snapshot.Error);
                                rollback = true;
                                break;
                            }
                            var existing = snapshot.Existing;
                            var isFirstMutation = snapshot.IsFirstMutation;

                            if (await EvaluateBatchFeatureLockAsync(
                                    context, layer, objectId.Value, "delete", cancellationToken)
                                    .ConfigureAwait(false) is { } deleteLockConflict)
                            {
                                responses.Add(CreateErrorResponse(request.Id, 423, "Locked", deleteLockConflict));
                                rollback = true;
                                break;
                            }

                            var deleteValidation = await BuildValidatedEditBatchAsync(
                                layer.Resource,
                                new ODataEditRequest
                                {
                                    Operation = ODataOperation.Delete,
                                    ObjectId = objectId.Value,
                                    IfMatch = GetHeaderValue(request.Headers, "If-Match"),
                                    IfNoneMatch = GetHeaderValue(request.Headers, "If-None-Match"),
                                    Payload = new ParsedFeaturePayload()
                                },
                                rollbackOnFailure: true,
                                cancellationToken);
                            if (deleteValidation.ErrorMessage != null ||
                                deleteValidation.Batch == null ||
                                deleteValidation.Batch.Value.Deletes.IsDefaultOrEmpty)
                            {
                                responses.Add(CreateErrorResponse(
                                    request.Id,
                                    400,
                                    "InvalidRequest",
                                    deleteValidation.ErrorMessage ?? "Invalid request data."));
                                rollback = true;
                                break;
                            }

                            if (!deleteRequests.TryGetValue(canonicalLayerId, out var deleteList))
                            {
                                deleteList = new List<(string requestId, long objectId, Feature existingFeature)>();
                                deleteRequests[canonicalLayerId] = deleteList;
                            }

                            deleteList.Add((request.Id, deleteValidation.Batch.Value.Deletes[0], existing));
                            preparedFeatures[target] = null;
                            stagedUpdates.Remove(target);
                            if (isFirstMutation)
                            {
                                RegisterPrecondition(preconditionsByLayer, canonicalLayerId, deleteValidation.Batch.Value.Deletes[0], ConditionsOf(request), existing);
                            }
                            writeLayerIds.Add(canonicalLayerId);
                            break;
                        }

                    default:
                        responses.Add(CreateErrorResponse(
                            request.Id,
                            405,
                            "MethodNotAllowed",
                            $"Method {request.Method} is not supported."));
                        rollback = true;
                        break;
                }
            }
            catch (ResourceAccessDeniedException)
            {
                rollback = true;
                responses.Add(CreateForbiddenResponse(request.Id));
            }
            // Intentional broad catch: a single malformed request within a changeset must not
            // abort the rest of the batch; already logged (Log.BatchRequestParseFailed) and
            // mapped to a per-request OData-format 400 error, with atomicity rollback below.
            catch (Exception ex) when (IsHandledBatchException(ex, cancellationToken))
            {
                Log.BatchRequestParseFailed(_logger, request.Id, ex);
                rollback = true;
                responses.Add(ExceptionMapper.IsLayerSourceRefusal(ex)
                    ? CreateLayerSourceRefusalResponse(request.Id, ex)
                    : CreateErrorResponse(request.Id, 400, "InvalidRequest", "Failed to parse request."));
            }
        }

        if (rollback)
        {
            // Mark all unprocessed as failed due to atomicity
            foreach (var request in requests.Where(r => !responses.Any(resp => resp.Id == r.Id)))
            {
                responses.Add(CreateErrorResponse(
                    request.Id,
                    424,
                    "DependencyFailed",
                    "Request failed due to atomicity group failure."));
            }
            return responses.ToImmutableArray();
        }

        if (writeLayerIds.Count > 1)
        {
            foreach (var request in requests.Where(r => !responses.Any(resp => resp.Id == r.Id)))
            {
                responses.Add(CreateErrorResponse(
                    request.Id,
                    400,
                    "InvalidRequest",
                    "Atomicity groups with write operations must target a single layer."));
            }

            return responses.ToImmutableArray();
        }

        var addCount = createRequests.Values.Sum(list => list.Count);
        var updateCount = updateRequests.Values.Sum(list => list.Count);
        var deleteCount = deleteRequests.Values.Sum(list => list.Count);

        // OData $batch change-set writes are Community. They still flow through the
        // shared edit processor, validation, authz, event, and telemetry paths below.

        if (EditLimitPolicy.Evaluate(new EditCounts(addCount, updateCount, deleteCount), _editLimits) is { } limitViolation)
        {
            var message = limitViolation.Kind == EditLimitViolationKind.FeaturesPerOperation
                ? $"Too many features in a single edit operation. Maximum per operation: {limitViolation.Limit}."
                : $"Too many edits in a single request. Maximum per request: {limitViolation.Limit}.";
            foreach (var request in requests.Where(r => !responses.Any(resp => resp.Id == r.Id)))
            {
                responses.Add(CreateErrorResponse(request.Id, 400, "InvalidRequest", message));
            }

            return responses.ToImmutableArray();
        }

        var pendingDeletedResponses = new List<ODataBatchResponseItem>();
        // Process writes in a batch with rollback on failure
        try
        {
            var layerIds = new HashSet<int>(createRequests.Keys);
            layerIds.UnionWith(updateRequests.Keys);
            layerIds.UnionWith(deleteRequests.Keys);

            foreach (var layerId in layerIds)
            {
                if (!layerMetaCache.TryGetValue(layerId, out var layer))
                {
                    continue;
                }

                var batch = new FeatureEditBatch { RollbackOnFailure = true };

                createRequests.TryGetValue(layerId, out var rawLayerCreates);
                updateRequests.TryGetValue(layerId, out var layerUpdates);
                deleteRequests.TryGetValue(layerId, out var layerDeletes);
                if ((rawLayerCreates?.Count ?? 0) == 0 && (layerUpdates?.Count ?? 0) == 0 && (layerDeletes?.Count ?? 0) == 0)
                {
                    continue;
                }

                if (rawLayerCreates is { Count: > 0 })
                {
                    batch = batch with { Creates = rawLayerCreates.Select(item => item.feature).ToImmutableArray() };
                }

                if (layerUpdates is { Count: > 0 })
                {
                    batch = batch with { Updates = layerUpdates.Select(item => item.feature).ToImmutableArray() };
                }

                if (layerDeletes is { Count: > 0 })
                {
                    batch = batch with { Deletes = layerDeletes.Select(item => item.objectId).ToImmutableArray() };
                }

                if (preconditionsByLayer.TryGetValue(layerId, out var layerPreconditions) &&
                    layerPreconditions.Count > 0)
                {
                    batch = batch with { Preconditions = layerPreconditions.ToImmutableArray() };
                }

                if (batch.IsEmpty)
                {
                    continue;
                }
                using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);
                var axisOrder = await ResolveAxisOrderAsync(layer, cancellationToken);

                var storedRows = layerDeletes is { Count: > 0 }
                    ? layerDeletes.ToDictionary(static item => item.objectId, static item => item.existingFeature)
                    : null;
                var gate = await ODataFeatureEditGate.PrepareAsync(
                    new ODataFeatureEditGate.Target(layer.StorageLayerId, layer.Resource, layer.Reader)
                    {
                        PublicLayerId = layer.PublicLayerId,
                        UpdatesAreCumulative = true,
                        HttpContext = context,
                        StoredRows = storedRows
                    },
                    batch,
                    cancellationToken).ConfigureAwait(false);
                if (!gate.IsAllowed)
                {
                    AppendGateFailureResponses(new GateFailureBatch
                    {
                        Responses = responses,
                        Requests = requests,
                        Gate = gate,
                        AffectedIds = CollectAffectedRequestIds(rawLayerCreates, layerUpdates, layerDeletes)
                    });
                    return responses.ToImmutableArray();
                }

                var layerCreates = FilterPendingCreates(createRequests, contentIdState, (layerId, baseUrl, layer.PublicLayerId, pendingDeletedResponses));
                (batch, gate) = ElideDeletedPreparedCreates(gate, rawLayerCreates, contentIdState.DeletedCreateIds);

                if (batch.IsEmpty)
                {
                    continue;
                }

                // Preserve per-subrequest correlation and protocol-level geometry-change
                // intent in the outbox payload: ApplyEditsAsync invokes the entry factory
                // once per row in creates-then-updates-then-deletes order, matching the
                // order we capture from layerCreates/Updates/Deletes here. Deletes default
                // to false for geometryChanged.
                Dictionary<string, IReadOnlyList<string>>? perOperationRequestIds = null;
                Dictionary<string, IReadOnlyList<bool>>? perOperationGeometryChanged = null;
                if ((layerCreates?.Count ?? 0) + (layerUpdates?.Count ?? 0) + (layerDeletes?.Count ?? 0) > 0)
                {
                    perOperationRequestIds = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                    perOperationGeometryChanged = new Dictionary<string, IReadOnlyList<bool>>(StringComparer.Ordinal);
                    if (layerCreates is { Count: > 0 })
                    {
                        perOperationRequestIds["create"] = layerCreates
                            .Select(item => $"{context.TraceIdentifier}:{item.requestId}")
                            .ToImmutableArray();
                        perOperationGeometryChanged["create"] = layerCreates
                            .Select(static item => item.geometryChanged)
                            .ToImmutableArray();
                    }
                    if (layerUpdates is { Count: > 0 })
                    {
                        perOperationRequestIds["update"] = layerUpdates
                            .Select(item => $"{context.TraceIdentifier}:{item.requestId}")
                            .ToImmutableArray();
                        // Use the per-row request-intent flag captured before
                        // CreateFeatureFromBodyAsync merged with the existing row;
                        // attribute-only PATCH on a spatial feature would otherwise
                        // be reported as a geometry change.
                        perOperationGeometryChanged["update"] = layerUpdates
                            .Select(static item => item.geometryChanged)
                            .ToImmutableArray();
                    }
                    if (layerDeletes is { Count: > 0 })
                    {
                        perOperationRequestIds["delete"] = layerDeletes
                            .Select(item => $"{context.TraceIdentifier}:{item.requestId}")
                            .ToImmutableArray();
                        perOperationGeometryChanged["delete"] = Enumerable
                            .Repeat(false, layerDeletes.Count)
                            .ToImmutableArray();
                    }
                }

                var atomicOutboxScopeData = await _mutationEventService.ResolveOutboxScopeAsync(
                    context,
                    layer.StorageLayerId,
                    HonuaTelemetry.Protocols.OData,
                    serviceProtocol: ODataProtocol,
                    layerSrid: layer.Srid,
                    perOperationRequestIds: perOperationRequestIds,
                    perOperationGeometryChanged: perOperationGeometryChanged,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                using var atomicOutboxScope = Honua.Core.Features.Infrastructure.Events.Outbox.FeatureMutationOutboxScope.BeginIfNotNull(atomicOutboxScopeData);
                var result = await _featureWriter.ApplyEditsAsync(layer.StorageLayerId, batch, cancellationToken);
                if (!result.WasRolledBack)
                {
                    await ODataFeatureEditGate.RunAfterAsync(gate, result).ConfigureAwait(false);
                }

                if (layerCreates != null)
                {
                    for (var i = 0; i < result.CreateResults.Length && i < layerCreates.Count; i++)
                    {
                        var createResult = result.CreateResults[i];
                        var (requestId, _, _) = layerCreates[i];

                        if (createResult.IsSuccess && createResult.ObjectId.HasValue)
                        {
                            responses.Add(await BuildAtomicCreateResponseAsync(
                                new AtomicCreateOutcome
                                {
                                    RequestId = requestId,
                                    ObjectId = createResult.ObjectId.Value,
                                    Layer = layer,
                                    AxisOrder = axisOrder,
                                    BaseUrl = baseUrl,
                                    ReadbackMode = await ResolveUpdateReadbackModeAsync(
                                        context, layer, cancellationToken).ConfigureAwait(false)
                                },
                                cancellationToken).ConfigureAwait(false));
                            AppendAtomicFollowUpResponses(contentIdState, (requestId, createResult.ObjectId.Value, baseUrl, layer.PublicLayerId), responses);
                        }
                        else
                        {
                            responses.Add(CreateErrorResponse(requestId, 400, "CreateFailed", createResult.ErrorMessage ?? "Create operation failed."));
                        }
                    }
                }

                if (layerUpdates != null)
                {
                    for (var i = 0; i < result.UpdateResults.Length && i < layerUpdates.Count; i++)
                    {
                        var updateResult = result.UpdateResults[i];
                        var (requestId, _, updatedFeature, _) = layerUpdates[i];

                        if (updateResult.IsSuccess)
                        {
                            var persistedObjectId = updateResult.ObjectId ?? updatedFeature.Id;
                            if (result.DeleteResults.Any(deleted => deleted.IsSuccess && deleted.ObjectId == persistedObjectId))
                            {
                                // A later delete in this atomic group intentionally removed
                                // the row. The earlier update succeeded without a final body.
                                responses.Add(CreateSuccessResponse(
                                    requestId,
                                    StatusCodes.Status204NoContent,
                                    null,
                                    storageLayerId: layer.StorageLayerId));
                                continue;
                            }
                            responses.Add(await BuildAtomicUpdateResponseAsync(
                                new AtomicUpdateOutcome
                                {
                                    RequestId = requestId,
                                    PersistedObjectId = persistedObjectId,
                                    Layer = layer,
                                    AxisOrder = axisOrder,
                                    BaseUrl = baseUrl,
                                    ReadbackMode = await ResolveUpdateReadbackModeAsync(
                                        context, layer, cancellationToken).ConfigureAwait(false)
                                },
                                cancellationToken).ConfigureAwait(false));
                        }
                        else if (updateResult.IsPreconditionFailure)
                        {
                            var updateRequest = requests.First(request => request.Id == requestId);
                            var failedCondition = updateResult.PreconditionFailureFeature is { } current
                                ? DescribeFailedPrecondition(updateRequest, layer, current) is not null
                                : ConditionsOf(updateRequest).ExpectsVersion;
                            responses.Add(CreateErrorResponse(
                                requestId,
                                failedCondition ? StatusCodes.Status412PreconditionFailed : StatusCodes.Status409Conflict,
                                failedCondition ? "PreconditionFailed" : "Conflict",
                                failedCondition
                                    ? "The conditional request does not match the current resource."
                                    : EditOperationResult.ConcurrentChangeMessage));
                        }
                        else
                        {
                            responses.Add(CreateErrorResponse(requestId, 400, "UpdateFailed", updateResult.ErrorMessage ?? "Update operation failed."));
                        }
                    }
                }

                if (layerDeletes != null)
                {
                    for (var i = 0; i < result.DeleteResults.Length && i < layerDeletes.Count; i++)
                    {
                        var deleteResult = result.DeleteResults[i];
                        var (requestId, _, existingFeature) = layerDeletes[i];

                        if (deleteResult.IsSuccess)
                        {
                            responses.Add(CreateSuccessResponse(
                                requestId,
                                204,
                                null,
                                mutationFeature: existingFeature,
                                storageLayerId: layer.StorageLayerId));
                        }
                        else if (deleteResult.IsPreconditionFailure)
                        {
                            responses.Add(CreateErrorResponse(
                                requestId,
                                412,
                                "PreconditionFailed",
                                "ETag does not match the current resource."));
                        }
                        else
                        {
                            responses.Add(CreateErrorResponse(requestId, 400, "DeleteFailed", deleteResult.ErrorMessage ?? "Delete operation failed."));
                        }
                    }
                }
            }

            responses.AddRange(pendingDeletedResponses);
        }
        catch (ResourceAccessDeniedException)
        {
            var ids = createRequests.Values.SelectMany(static list => list.Select(static c => c.requestId))
                .Concat(updateRequests.Values.SelectMany(static list => list.Select(static u => u.requestId)))
                .Concat(deleteRequests.Values.SelectMany(static list => list.Select(static d => d.requestId)));
            AppendAtomicAccessDeniedResponses(new AtomicGroupAccessDeniedContext
            {
                RequestIds = ids,
                Responses = responses
            });
        }
        // Intentional broad catch: this wraps the whole atomic-group transaction; already
        // logged (Log.BatchAtomicGroupFailed) and every write in the group is mapped to a
        // per-request OData-format 500 error below so atomicity semantics are preserved.
        catch (Exception ex) when (IsHandledBatchException(ex, cancellationToken))
        {
            Log.BatchAtomicGroupFailed(_logger, ex);

            // Mark all write operations as failed
            foreach (var createList in createRequests.Values)
            {
                foreach (var (requestId, _, _) in createList.Where(c => !responses.Any(r => r.Id == c.requestId)))
                {
                    responses.Add(CreateErrorResponse(requestId, 500, "TransactionFailed", "Atomic group transaction failed."));
                }
            }

            foreach (var updateList in updateRequests.Values)
            {
                foreach (var (requestId, _, _, _) in updateList.Where(u => !responses.Any(r => r.Id == u.requestId)))
                {
                    responses.Add(CreateErrorResponse(requestId, 500, "TransactionFailed", "Atomic group transaction failed."));
                }
            }

            foreach (var deleteList in deleteRequests.Values)
            {
                foreach (var (requestId, _, _) in deleteList.Where(d => !responses.Any(r => r.Id == d.requestId)))
                {
                    responses.Add(CreateErrorResponse(requestId, 500, "TransactionFailed", "Atomic group transaction failed."));
                }
            }
        }

        return responses.ToImmutableArray();
    }

    private static async Task<string?> EvaluateBatchFeatureLockAsync(
        HttpContext context,
        ODataBatchLayerContext layer,
        long objectId,
        string operation,
        CancellationToken cancellationToken)
    {
        var locks = context.RequestServices?.GetService<IFeatureLockService>();
        if (!await FeatureEditLockEnforcement.IsEvaluationRequiredAsync(locks, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var conflict = await FeatureEditLockEnforcement.EvaluateRequestAsync(
            context,
            FeatureEditLockEnforcement.ResolveServiceName(layer.Service, layer.Publication),
            FeatureEditLockEnforcement.ResolveLayerId(layer.Publication, layer.PublicLayerId),
            objectId,
            operation,
            cancellationToken).ConfigureAwait(false);

        return conflict is null ? null : FeatureEditLockEnforcement.Describe(conflict);
    }

    private static Feature MergePreparedSnapshot(Feature baseline, Feature overlay)
    {
        var attributes = MergeAttributeDictionaries(baseline.Attributes, overlay.Attributes);
        var editValidationAttributes = baseline.EditValidationAttributes is { } priorValidation
            ? MergeAttributeDictionaries(priorValidation, overlay.Attributes)
            : null;
        return Feature.Create(overlay.Id, overlay.Geometry, attributes) with
        {
            EditValidationAttributes = editValidationAttributes,
        };
    }

    private static Feature MergeCumulativeUpdate(Feature priorUpdate, Feature overlay)
    {
        var attributes = MergeAttributeDictionaries(priorUpdate.Attributes, overlay.Attributes);
        var removals = MergeExplicitAttributeRemovals(priorUpdate.ExplicitAttributeRemovals, overlay);
        var preservedNames = MergeStringSets(priorUpdate.PreservedAttributeNames, overlay.PreservedAttributeNames);
        return overlay with
        {
            Attributes = attributes,
            PreserveOmittedMaskedAttributes = priorUpdate.PreserveOmittedMaskedAttributes && overlay.PreserveOmittedMaskedAttributes,
            ExplicitAttributeRemovals = removals,
            PreservedAttributeNames = preservedNames,
        };
    }

    private static ImmutableDictionary<string, object?> MergeAttributeDictionaries(
        IReadOnlyDictionary<string, object?> baseline,
        IReadOnlyDictionary<string, object?> overlay)
    {
        var merged = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in baseline)
        {
            merged[kvp.Key] = kvp.Value;
        }

        foreach (var kvp in overlay)
        {
            merged[kvp.Key] = kvp.Value;
        }

        return merged.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static ImmutableArray<string> MergeExplicitAttributeRemovals(
        ImmutableArray<string> priorRemovals,
        Feature overlay)
    {
        var retainedPrior = priorRemovals.IsDefaultOrEmpty
            ? []
            : priorRemovals.Where(name => !overlay.Attributes.ContainsKey(name)).ToImmutableArray();
        return MergeStringSets(retainedPrior, overlay.ExplicitAttributeRemovals);
    }

    private static ImmutableArray<string> MergeStringSets(
        ImmutableArray<string> first,
        ImmutableArray<string> second)
    {
        if (first.IsDefaultOrEmpty)
        {
            return second;
        }

        if (second.IsDefaultOrEmpty)
        {
            return first;
        }

        return first.Concat(second).Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray();
    }
}

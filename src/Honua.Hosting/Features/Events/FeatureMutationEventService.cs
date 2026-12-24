// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Infrastructure.Events;

internal sealed class FeatureMutationEventService(
    IFeatureChangeEventPublisher featureChangeEventPublisher,
    OutputCacheInvalidationService? outputCacheInvalidationService = null,
    ILogger<FeatureMutationEventService>? logger = null,
    IOutboxCapabilityProvider? outboxCapabilityProvider = null)
{
    private readonly IFeatureChangeEventPublisher _featureChangeEventPublisher = featureChangeEventPublisher
        ?? throw new ArgumentNullException(nameof(featureChangeEventPublisher));
    private readonly OutputCacheInvalidationService? _outputCacheInvalidationService = outputCacheInvalidationService;
    private readonly ILogger<FeatureMutationEventService> _logger = logger ?? NullLogger<FeatureMutationEventService>.Instance;
    private readonly IOutboxCapabilityProvider? _outboxCapabilityProvider = outboxCapabilityProvider;

    public FeatureMutationEventService ForWriter(IFeatureWriter writer) =>
        new(_featureChangeEventPublisher, _outputCacheInvalidationService, _logger, writer as IOutboxCapabilityProvider);

    public bool OutboxEnabled => _outboxCapabilityProvider?.SupportsTransactionalOutbox == true;

    public Task InvalidateLayerAsync(string? serviceId, int serviceLayerIndex, CancellationToken cancellationToken)
        => _outputCacheInvalidationService?.InvalidateEditedLayerAsync(serviceId, serviceLayerIndex, cancellationToken)
           ?? Task.CompletedTask;

    public Task InvalidateStorageLayerAsync(int storageLayerId, CancellationToken cancellationToken)
        => _outputCacheInvalidationService?.InvalidateEditedStorageLayerAsync(storageLayerId, cancellationToken)
           ?? Task.CompletedTask;

    public Task InvalidateCollectionAsync(string? collectionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(collectionId) || _outputCacheInvalidationService is null)
        {
            return Task.CompletedTask;
        }

        return _outputCacheInvalidationService.InvalidateEditedCollectionAsync(collectionId, cancellationToken);
    }

    public async Task InvalidatePublishedLayerAsync(MetadataV2Layer publication, int storageLayerId)
    {
        ArgumentNullException.ThrowIfNull(publication);
        await InvalidateStorageLayerAsync(storageLayerId, CancellationToken.None).ConfigureAwait(false);

        var publicationId = publication.Metadata.Id;
        if (!string.IsNullOrWhiteSpace(publicationId))
        {
            await InvalidateCollectionAsync(publicationId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public static async Task<string> ResolveServiceIdAsync(
        HttpContext context,
        int layerId,
        string serviceProtocol,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var serviceId = await LayerValidationHelpers.ResolvePrimaryServiceNameByProtocolV2Async(
            context,
            layerId,
            serviceProtocol,
            cancellationToken).ConfigureAwait(false);

        return serviceId ?? layerId.ToString(CultureInfo.InvariantCulture);
    }

    // The scope is activated synchronously because an async callee's execution-context changes are invisible to the caller, and geometry-changed defaults to false so a partial update is not reported as a geometry change.
    public async Task<FeatureMutationOutboxScopeData?> ResolveOutboxScopeAsync(
        HttpContext context,
        int layerId,
        string protocol,
        string? sourceId = null,
        string? serviceId = null,
        string? serviceProtocol = null,
        string? requestId = null,
        int? layerSrid = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? perOperationRequestIds = null,
        bool? geometryChanged = null,
        IReadOnlyDictionary<string, IReadOnlyList<bool>>? perOperationGeometryChanged = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(protocol);

        if (!OutboxEnabled)
        {
            return null;
        }

        var resolvedServiceId = !string.IsNullOrWhiteSpace(serviceId)
            ? serviceId
            : !string.IsNullOrWhiteSpace(serviceProtocol)
                ? await ResolveServiceIdAsync(context, layerId, serviceProtocol, cancellationToken).ConfigureAwait(false)
                : layerId.ToString(CultureInfo.InvariantCulture);

        var resolvedRequestId = !string.IsNullOrWhiteSpace(requestId)
            ? requestId
            : context.TraceIdentifier;

        var resolvedSourceId = !string.IsNullOrWhiteSpace(sourceId) ? sourceId : protocol;
        var resolvedGeometryChanged = geometryChanged ?? false;
        var operationInstanceId = ReadHeader(context, "X-Honua-Operation-Instance-Id");
        var correlationId = context.TraceIdentifier;
        var auditId = ReadHeader(context, "X-Honua-Audit-Id");
        var proposalId = ReadHeader(context, "X-Honua-Proposal-Id");

        Dictionary<string, Queue<string>>? perOperationRequestIdQueues = null;
        if (perOperationRequestIds is { Count: > 0 })
        {
            perOperationRequestIdQueues = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
            foreach (var (operationKind, ids) in perOperationRequestIds)
            {
                if (string.IsNullOrWhiteSpace(operationKind) || ids is null || ids.Count == 0)
                {
                    continue;
                }

                perOperationRequestIdQueues[operationKind] = new Queue<string>(ids);
            }
        }

        Dictionary<string, Queue<bool>>? perOperationGeometryChangedQueues = null;
        if (perOperationGeometryChanged is { Count: > 0 })
        {
            perOperationGeometryChangedQueues = new Dictionary<string, Queue<bool>>(StringComparer.Ordinal);
            foreach (var (operationKind, flags) in perOperationGeometryChanged)
            {
                if (string.IsNullOrWhiteSpace(operationKind) || flags is null || flags.Count == 0)
                {
                    continue;
                }

                perOperationGeometryChangedQueues[operationKind] = new Queue<bool>(flags);
            }
        }

        // Currently bound per-row metadata. Mutated by BeginRowAttempt at the start of
        // each attempted row mutation so a failed row consumes its queued metadata even
        // when the mutation never reaches EntryFactory; otherwise non-rollback batches
        // (RollbackOnFailure=false in WFS / GeoServices applyEdits) would shift the queued
        // GeometryChanged / request-id onto the next successful row of the same kind.
        var boundRequestId = resolvedRequestId;
        var boundGeometryChanged = resolvedGeometryChanged;

        return new FeatureMutationOutboxScopeData
        {
            BeginRowAttempt = operation =>
            {
                // Advance per-kind request-id queue (no-op when the caller did not seed one).
                boundRequestId = perOperationRequestIdQueues is not null
                    && perOperationRequestIdQueues.TryGetValue(operation, out var requestIdQueue)
                    && requestIdQueue.Count > 0
                        ? requestIdQueue.Dequeue()
                        : resolvedRequestId;

                // Advance per-kind geometryChanged queue. The protocol layer is the source
                // of truth for whether the originating request intended to mutate geometry;
                // inferring from the post-mutation snapshot would over-report PATCH/merge
                // updates that preserve the prior geometry untouched.
                boundGeometryChanged = perOperationGeometryChangedQueues is not null
                    && perOperationGeometryChangedQueues.TryGetValue(operation, out var geometryChangedQueue)
                    && geometryChangedQueue.Count > 0
                        ? geometryChangedQueue.Dequeue()
                        : resolvedGeometryChanged;
            },
            EntryFactory = (objectId, operation, snapshot) => BuildEntry(new OutboxEntryContext
            {
                ServiceId = resolvedServiceId,
                LayerId = layerId,
                ObjectId = objectId,
                Operation = operation,
                Protocol = protocol,
                SourceId = resolvedSourceId,
                RequestId = boundRequestId,
                Snapshot = snapshot,
                LayerSrid = layerSrid,
                GeometryChanged = boundGeometryChanged,
                OperationInstanceId = operationInstanceId,
                CorrelationId = correlationId,
                AuditId = auditId,
                ProposalId = proposalId,
                Logger = _logger,
            })
        };
    }

    public async Task PublishAsync(
        HttpContext context,
        int layerId,
        long objectId,
        string operation,
        string protocol,
        CancellationToken cancellationToken,
        Feature? mutationFeature = null,
        string? serviceId = null,
        string? serviceProtocol = null,
        string? requestId = null,
        bool? geometryChanged = null,
        double[]? geometryEnvelope = null,
        string? propertiesJson = null,
        string? geometryJson = null,
        int? geometrySrid = null,
        int? layerSrid = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(protocol);

        // When the active provider supports a transactional outbox, the outbox row was
        // committed inside the mutation transaction and the dispatcher will publish it.
        // Skipping this fire-and-forget publish prevents a duplicate event from racing the
        // dispatcher and avoids charging the request hot path for an extra append round trip.
        if (OutboxEnabled)
        {
            return;
        }

        var resolvedServiceId = !string.IsNullOrWhiteSpace(serviceId)
            ? serviceId
            : !string.IsNullOrWhiteSpace(serviceProtocol)
                ? await ResolveServiceIdAsync(context, layerId, serviceProtocol, cancellationToken).ConfigureAwait(false)
                : layerId.ToString(CultureInfo.InvariantCulture);

        var resolvedRequestId = !string.IsNullOrWhiteSpace(requestId)
            ? requestId
            : context.TraceIdentifier;

        if ((geometryEnvelope is null || propertiesJson is null || geometryJson is null || geometrySrid is null) &&
            mutationFeature is not null)
        {
            // Pass layerSrid as the enrichment fallback so mutation paths whose default
            // GeometryWkbWriter does not embed SRID (gRPC ApplyEdits, WFS Transaction) still
            // emit geometry/geometryCrs to streaming subscribers.
            var enrichment = FeatureChangeEventEnrichment.FromFeatureSnapshot(mutationFeature, layerSrid, _logger);
            geometryEnvelope ??= enrichment.GeometryEnvelope;
            propertiesJson ??= enrichment.PropertiesJson;
            geometryJson ??= enrichment.GeometryJson;
            geometrySrid ??= enrichment.GeometrySrid;
        }
        else if (geometrySrid is null && layerSrid is > 0)
        {
            // Caller pre-supplied geometryJson but no SRID; honor the layer SRID
            // fallback so the paired-contract guard below does not strip a known
            // GeoJSON when the originating protocol knows the layer CRS.
            geometrySrid = layerSrid;
        }

        // Geodesy invariant guard: emit geometry and geometryCrs as a pair, or
        // omit both. Mirrors the enrichment-layer guard so streaming subscribers
        // and webhook consumers never observe ambiguous coordinates (geometry
        // without CRS) or orphaned CRS metadata (CRS without coordinates — for
        // example a delete event that supplied layerSrid as a fallback but had
        // no before-image to enrich into geometryJson).
        if (geometryJson is null || geometrySrid is null)
        {
            geometryJson = null;
            geometrySrid = null;
        }

        var requestPayload = new FeatureChangeEventRequest
        {
            EventId = Guid.NewGuid().ToString("N"),
            SourceId = protocol,
            ServiceId = resolvedServiceId,
            LayerId = layerId,
            ObjectId = objectId,
            Operation = operation,
            Protocol = protocol,
            RequestId = resolvedRequestId,
            OperationInstanceId = ReadHeader(context, "X-Honua-Operation-Instance-Id"),
            CorrelationId = context.TraceIdentifier,
            AuditId = ReadHeader(context, "X-Honua-Audit-Id"),
            ProposalId = ReadHeader(context, "X-Honua-Proposal-Id"),
            GeometryChanged = geometryChanged ?? false,
            GeometryEnvelope = geometryEnvelope,
            PropertiesJson = propertiesJson,
            GeometryJson = geometryJson,
            GeometrySrid = geometrySrid
        };

        try
        {
            await _featureChangeEventPublisher.PublishAsync(
                requestPayload,
                CancellationToken.None).ConfigureAwait(false);
        }
        // Intentional: this fires after the mutation's database transaction has already
        // committed, so a notification failure here must never fail (or appear to fail) the
        // mutation itself — log and continue. PublishAsync already catches internally; this
        // is belt-and-braces against a future change there.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FeatureMutationEventLog.PublishAfterCommitFailed(
                _logger,
                requestPayload.EventId,
                requestPayload.ServiceId,
                requestPayload.LayerId,
                requestPayload.ObjectId,
                requestPayload.Operation,
                requestPayload.Protocol,
                ex);
        }
    }

    private sealed class OutboxEntryContext
    {
        public required string ServiceId { get; init; }
        public required int LayerId { get; init; }
        public required long ObjectId { get; init; }
        public required string Operation { get; init; }
        public required string Protocol { get; init; }
        public required string SourceId { get; init; }
        public required string RequestId { get; init; }
        public Feature? Snapshot { get; init; }
        public int? LayerSrid { get; init; }
        public bool GeometryChanged { get; init; }
        public string? OperationInstanceId { get; init; }
        public string? CorrelationId { get; init; }
        public string? AuditId { get; init; }
        public string? ProposalId { get; init; }
        public required ILogger Logger { get; init; }
    }

    private static FeatureChangeOutboxEntry BuildEntry(OutboxEntryContext entry)
    {
        var enrichment = FeatureChangeEventEnrichment.FromFeatureSnapshot(entry.Snapshot, entry.LayerSrid, entry.Logger);
        var geometryJson = enrichment.GeometryJson;
        var geometrySrid = enrichment.GeometrySrid;
        if (geometryJson is null || geometrySrid is null)
        {
            // Geodesy invariant — strip both halves of the pair when either is missing.
            geometryJson = null;
            geometrySrid = null;
        }

        var eventId = Guid.NewGuid().ToString("N");
        // Capture mutation time once so the serialized payload and the outbox row's
        // CreatedAt agree, and so a delayed/retried dispatcher append does not re-stamp
        // the event with the dispatch time. Replay from/to filtering uses
        // FeatureChangeEvent.Timestamp, so the persisted timestamp must reflect when the
        // mutation happened — not when the dispatcher got around to publishing it.
        var mutationTimestamp = DateTimeOffset.UtcNow;
        var request = new FeatureChangeEventRequest
        {
            EventId = eventId,
            SourceId = entry.SourceId,
            ServiceId = entry.ServiceId,
            LayerId = entry.LayerId,
            ObjectId = entry.ObjectId,
            Operation = entry.Operation,
            Protocol = entry.Protocol,
            RequestId = entry.RequestId,
            OperationInstanceId = entry.OperationInstanceId,
            CorrelationId = entry.CorrelationId,
            AuditId = entry.AuditId,
            ProposalId = entry.ProposalId,
            Timestamp = mutationTimestamp,
            GeometryChanged = entry.GeometryChanged,
            GeometryEnvelope = enrichment.GeometryEnvelope,
            PropertiesJson = enrichment.PropertiesJson,
            GeometryJson = geometryJson,
            GeometrySrid = geometrySrid,
        };

        var payload = JsonSerializer.Serialize(
            request,
            FeatureChangeEventsJsonContext.Default.FeatureChangeEventRequest);

        return new FeatureChangeOutboxEntry
        {
            OutboxId = Guid.NewGuid(),
            ServiceId = entry.ServiceId,
            LayerId = entry.LayerId,
            ObjectId = entry.ObjectId,
            Operation = entry.Operation,
            Protocol = entry.Protocol,
            SourceId = entry.SourceId,
            RequestId = entry.RequestId,
            EventId = eventId,
            OperationInstanceId = entry.OperationInstanceId,
            CorrelationId = entry.CorrelationId,
            AuditId = entry.AuditId,
            ProposalId = entry.ProposalId,
            EventPayload = payload,
            Status = OutboxStatuses.Pending,
            RetryCount = 0,
            CreatedAt = mutationTimestamp,
        };
    }

    private static string? ReadHeader(HttpContext context, string name)
        => context.Request.Headers.TryGetValue(name, out var values) && values.Count > 0
            ? values[0]
            : null;

}

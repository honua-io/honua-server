// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;

namespace Honua.Core.Features.Temporal.Services;

public sealed partial class TemporalHistoryService : ITemporalHistoryService
{
    private const int DefaultLimit = 1000;
    private const int MaxLimit = 10000;

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IChangeTracker _changeTracker;
    private readonly IFeatureReader _featureReader;
    private readonly ITemporalHistoryStore _historyStore;
    private readonly ITemporalCheckpointResolver _checkpointResolver;
    private readonly ITemporalMaskingPolicy _maskingPolicy;
    private readonly ITemporalRollbackRunner _rollbackRunner;

    public TemporalHistoryService(
        IMetadataV2GraphProvider graphProvider,
        IChangeTracker changeTracker,
        IFeatureReader featureReader,
        ITemporalHistoryStore historyStore,
        ITemporalCheckpointResolver checkpointResolver,
        ITemporalMaskingPolicy maskingPolicy,
        ITemporalRollbackRunner rollbackRunner)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _changeTracker = changeTracker ?? throw new ArgumentNullException(nameof(changeTracker));
        _featureReader = featureReader ?? throw new ArgumentNullException(nameof(featureReader));
        _historyStore = historyStore ?? throw new ArgumentNullException(nameof(historyStore));
        _checkpointResolver = checkpointResolver ?? throw new ArgumentNullException(nameof(checkpointResolver));
        _maskingPolicy = maskingPolicy ?? throw new ArgumentNullException(nameof(maskingPolicy));
        _rollbackRunner = rollbackRunner ?? throw new ArgumentNullException(nameof(rollbackRunner));
    }

    public async Task<TemporalCapability> GetCapabilityAsync(
        string serviceId,
        int layerId,
        CancellationToken cancellationToken = default)
    {
        var resolved = await ResolveLayerAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);

        var temporalColumn = resolved.StorageMapping?.TemporalColumn;
        var historyCapable = !string.IsNullOrWhiteSpace(temporalColumn)
            && resolved.StorageLayerId is not null
            && IsHistoryTrackingTracker(_changeTracker);

        long? currentGeneration = null;
        if (historyCapable)
        {
            currentGeneration = await _changeTracker
                .GetCurrentGenerationAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        return new TemporalCapability(
            ServiceId: serviceId,
            LayerId: layerId,
            LayerName: resolved.Resource.Metadata.Name,
            SupportsHistory: historyCapable,
            SupportsAsOf: historyCapable,
            TemporalColumn: temporalColumn,
            CursorKind: TemporalCursorKind.Generation,
            CurrentGeneration: currentGeneration,
            DeferredCapabilities: new TemporalDeferredCapabilities(
                // History-capable layers support diff/timeline/attribution/rollback.
                SupportsDiff: historyCapable,
                SupportsTimeline: historyCapable,
                SupportsAttribution: historyCapable,
                SupportsRollback: historyCapable && !resolved.IsSourceBacked));
    }

    public async Task<TemporalAsOfResult> ReadAsOfAsync(
        string serviceId,
        int layerId,
        TemporalAsOfRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Generation is not null && request.Timestamp is not null)
        {
            throw new TemporalValidationException(
                "Specify either a generation cursor or a timestamp cursor, not both.");
        }

        // There is no timestamp-to-generation index. Reject timestamp cursors instead of
        // treating them as generation zero and returning the full change feed.
        if (request.Timestamp is not null)
        {
            throw new TemporalValidationException(
                "Timestamp cursors are not yet supported in this slice; use a generation cursor. "
                + "Timestamp-to-generation resolution is a #1166 follow-up.");
        }

        if (request.Generation is < 0)
        {
            throw new TemporalValidationException("Generation cursor must be non-negative.");
        }

        if (request.Limit is <= 0)
        {
            throw new TemporalValidationException("Limit must be greater than zero when provided.");
        }

        var resolved = await ResolveLayerAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);

        var temporalColumn = resolved.StorageMapping?.TemporalColumn;
        if (string.IsNullOrWhiteSpace(temporalColumn)
            || resolved.StorageLayerId is null
            || !IsHistoryTrackingTracker(_changeTracker))
        {
            throw new TemporalNotSupportedException(
                $"Layer '{resolved.Resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' "
                + "does not support temporal history reads.");
        }

        RefuseFilteredLayer(resolved);
        var storageLayerId = resolved.StorageLayerId.Value;

        // Timestamp cursors are rejected above; slice 1 only resolves generation cursors.
        const TemporalCursorKind requestedKind = TemporalCursorKind.Generation;

        var currentGeneration = await _changeTracker
            .GetCurrentGenerationAsync(cancellationToken)
            .ConfigureAwait(false);

        // The cursor is a generation (changes since this generation, exclusive). A cursor at or beyond
        // the current generation resolves to the current generation, yielding an empty delta.
        var resolvedGeneration = request.Generation ?? 0L;
        if (resolvedGeneration > currentGeneration)
        {
            resolvedGeneration = currentGeneration;
        }

        var limit = Math.Min(request.Limit ?? DefaultLimit, MaxLimit);

        // The page bound goes into the change-log read itself, not only onto its result.
        var changes = await _changeTracker
            .GetChangesInWindowAsync(
                new FeatureChangeWindow
                {
                    SinceGeneration = resolvedGeneration,
                    ThroughGeneration = currentGeneration,
                    LayerIds = [storageLayerId],
                    Limit = limit
                },
                cancellationToken)
            .ConfigureAwait(false);

        // Bound the page first, then batch-fetch the surviving features' current snapshots with a
        // single ObjectIds query instead of one feature read per change (avoids up to MaxLimit
        // sequential round-trips per request).
        var pageCount = Math.Min(changes.Count, limit);
        var survivingIds = new HashSet<long>();
        for (var i = 0; i < pageCount; i++)
        {
            if ((TemporalChangeKind)(short)changes[i].Operation != TemporalChangeKind.Delete)
            {
                survivingIds.Add(changes[i].ObjectId);
            }
        }

        using var layerScope = LayerDefinitionFilterScope.Push(resolved.Publication);
        var attributesById = await FetchAttributesByIdAsync(storageLayerId, survivingIds, cancellationToken)
            .ConfigureAwait(false);

        var states = ImmutableArray.CreateBuilder<TemporalFeatureState>(pageCount);
        for (var i = 0; i < pageCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var change = changes[i];
            var kind = (TemporalChangeKind)(short)change.Operation;

            // Surviving features (insert/update) expose their current attribute snapshot; deleted
            // features have no retained attribute state in this slice.
            IReadOnlyDictionary<string, object?>? attributes = null;
            if (kind != TemporalChangeKind.Delete
                && attributesById.TryGetValue(change.ObjectId, out var current))
            {
                attributes = current;
            }

            states.Add(new TemporalFeatureState(
                ObjectId: change.ObjectId,
                NetOperation: kind,
                ChangedAtUtc: change.ChangedAt.ToUniversalTime(),
                Attributes: attributes));
        }

        return new TemporalAsOfResult(
            ServiceId: serviceId,
            LayerId: layerId,
            RequestedCursorKind: requestedKind,
            ResolvedGeneration: resolvedGeneration,
            CurrentGeneration: currentGeneration,
            Features: states.ToImmutable());
    }

    // Batch-fetches the current attribute snapshots for the supplied object ids with a single
    // feature query (FeatureQuery.ObjectIds) instead of one GetAsync round-trip per object.
    [RequiresPublishedLayerScope]
    private async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>>> FetchAttributesByIdAsync(
        int storageLayerId,
        HashSet<long> objectIds,
        CancellationToken cancellationToken)
    {
        if (objectIds.Count == 0)
        {
            return ImmutableDictionary<long, IReadOnlyDictionary<string, object?>>.Empty;
        }

        var query = new FeatureQuery
        {
            ObjectIds = objectIds.ToImmutableArray(),
            Limit = objectIds.Count
        };

        var result = await _featureReader
            .QueryAsync(storageLayerId, query, cancellationToken)
            .ConfigureAwait(false);

        var attributesById = new Dictionary<long, IReadOnlyDictionary<string, object?>>(result.Items.Length);
        foreach (var feature in result.Items)
        {
            attributesById[feature.Id] = feature.Attributes;
        }

        return attributesById;
    }

    private async Task<ResolvedLayer> ResolveLayerAsync(
        string serviceId,
        int layerId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(serviceId))
        {
            throw new TemporalLayerNotFoundException("Service id is required.");
        }

        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        var service = snapshot.Index.ServicesById.TryGetValue(serviceId, out var byId)
            ? byId
            : snapshot.FindService(serviceId);
        if (service is null)
        {
            throw new TemporalLayerNotFoundException($"Service '{serviceId}' was not found.");
        }

        var publication = snapshot.FindPublicationByLayerIndex(service.Metadata.Id, layerId);
        if (publication is null)
        {
            throw new TemporalLayerNotFoundException(
                $"Layer '{layerId}' was not found on service '{serviceId}'.");
        }

        var resource = snapshot.ResolveResource(publication);
        if (!snapshot.IsRoutable(publication))
        {
            throw new TemporalLayerNotFoundException(
                $"Layer '{layerId}' on service '{serviceId}' does not resolve to an active resource.");
        }

        var storageBinding = snapshot.ResolveStorageBinding(publication);
        FeatureStorageMapping? storageMapping = null;
        int? storageLayerId = null;
        if (storageBinding is { StorageType: MetadataV2StorageType.RelationalTable })
        {
            storageMapping = FeatureStorageMapping.FromMetadata(resource!, storageBinding);
            storageLayerId = storageBinding.StorageLayerId;
        }

        return new ResolvedLayer(service, publication, resource!, storageMapping, storageLayerId)
        {
            IsSourceBacked = ManagedWriteStorage.SourceTableOf(snapshot, publication) is not null
        };
    }

    // Read-only providers (DuckDB, MySQL/MariaDB) register a no-op change tracker so DI activation
    // succeeds; those layers cannot answer history reads even if a temporal column is configured.
    private static bool IsHistoryTrackingTracker(IChangeTracker tracker)
        => tracker is not Honua.Core.Features.FeatureStore.ReadOnlyProviders.NoOpChangeTracker;

    private sealed record ResolvedLayer(
        MetadataV2Service Service,
        MetadataV2Layer Publication,
        MetadataV2Object Resource,
        FeatureStorageMapping? StorageMapping,
        int? StorageLayerId)
    {
        public bool IsSourceBacked { get; init; }
    }
}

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
    private readonly TemporalLayerSecurityGuard _securityGuard;

    public TemporalHistoryService(
        IMetadataV2GraphProvider graphProvider,
        IChangeTracker changeTracker,
        IFeatureReader featureReader,
        ITemporalHistoryStore historyStore,
        ITemporalCheckpointResolver checkpointResolver,
        ITemporalMaskingPolicy maskingPolicy,
        ITemporalRollbackRunner rollbackRunner)
        : this(new TemporalHistoryDependencies
        {
            GraphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider)),
            ChangeTracker = changeTracker ?? throw new ArgumentNullException(nameof(changeTracker)),
            FeatureReader = featureReader ?? throw new ArgumentNullException(nameof(featureReader)),
            HistoryStore = historyStore ?? throw new ArgumentNullException(nameof(historyStore)),
            CheckpointResolver = checkpointResolver ?? throw new ArgumentNullException(nameof(checkpointResolver)),
            MaskingPolicy = maskingPolicy ?? throw new ArgumentNullException(nameof(maskingPolicy)),
            RollbackRunner = rollbackRunner ?? throw new ArgumentNullException(nameof(rollbackRunner)),
            ReadSecurity = new LayerReadSecurityResolver(graphProvider, filterExpressionService: null, rlsFilterSource: null, fieldMaskSource: null),
        })
    {
    }

    public TemporalHistoryService(TemporalHistoryDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        _graphProvider = dependencies.GraphProvider ?? throw new ArgumentNullException(nameof(dependencies));
        _changeTracker = dependencies.ChangeTracker ?? throw new ArgumentNullException(nameof(dependencies));
        _featureReader = dependencies.FeatureReader ?? throw new ArgumentNullException(nameof(dependencies));
        _historyStore = dependencies.HistoryStore ?? throw new ArgumentNullException(nameof(dependencies));
        _checkpointResolver = dependencies.CheckpointResolver ?? throw new ArgumentNullException(nameof(dependencies));
        _maskingPolicy = dependencies.MaskingPolicy ?? throw new ArgumentNullException(nameof(dependencies));
        _rollbackRunner = dependencies.RollbackRunner ?? throw new ArgumentNullException(nameof(dependencies));
        var readSecurity = dependencies.ReadSecurity
            ?? new LayerReadSecurityResolver(_graphProvider, filterExpressionService: null, rlsFilterSource: null, fieldMaskSource: null);
        _securityGuard = new TemporalLayerSecurityGuard(new TemporalLayerSecurityOptions
        {
            ReadSecurity = readSecurity,
            RlsPolicyStore = dependencies.RlsPolicyStore,
            FieldMaskPolicyStore = dependencies.FieldMaskPolicyStore,
            MaskingPolicy = _maskingPolicy,
        });
    }

    public async Task<TemporalCapability> GetCapabilityAsync(
        string serviceId,
        int layerId,
        CancellationToken cancellationToken = default)
    {
        var resolved = await ResolveLayerAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);
        var securityTarget = ToSecurityTarget(resolved, serviceId, layerId);
        var temporalColumn = resolved.StorageMapping?.TemporalColumn;
        var historyCapable = await IsHistoryCapableAsync(resolved, temporalColumn, cancellationToken).ConfigureAwait(false);

        long? currentGeneration = null;
        var rollbackSupported = false;
        if (historyCapable)
        {
            currentGeneration = await _changeTracker.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
            rollbackSupported = !resolved.IsSourceBacked
                && !await _securityGuard.HasRollbackBlockingPoliciesAsync(securityTarget, cancellationToken).ConfigureAwait(false);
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
                SupportsDiff: historyCapable,
                SupportsTimeline: historyCapable,
                SupportsAttribution: historyCapable,
                SupportsRollback: rollbackSupported));
    }

    private async Task<bool> IsHistoryCapableAsync(
        ResolvedLayer resolved,
        string? temporalColumn,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(temporalColumn)
            || resolved.StorageLayerId is null
            || !IsHistoryTrackingTracker(_changeTracker)
            || TemporalLayerSecurityGuard.HasPermanentFilter(resolved.Snapshot, resolved.Resource, resolved.Publication))
        {
            return false;
        }

        return !await _securityGuard.HasActiveRowLevelSecurityAsync(resolved.Resource, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TemporalAsOfResult> ReadAsOfAsync(
        string serviceId,
        int layerId,
        TemporalAsOfRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pageCursor = ValidateAsOfRequest(request);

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

        await _securityGuard
            .EnsureReadableAsync(ToSecurityTarget(resolved, serviceId, layerId), cancellationToken)
            .ConfigureAwait(false);
        var maskedFields = await _securityGuard
            .ResolveMaskedFieldsAsync(resolved.Resource, cancellationToken)
            .ConfigureAwait(false);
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

        var throughGeneration = ResolveAsOfThroughGeneration(pageCursor, resolvedGeneration, currentGeneration);
        var limit = Math.Min(request.Limit ?? DefaultLimit, MaxLimit);

        var changes = await _changeTracker
            .GetChangesInWindowAsync(
                new FeatureChangeWindow
                {
                    SinceGeneration = resolvedGeneration,
                    ThroughGeneration = throughGeneration,
                    LayerIds = [storageLayerId],
                    Limit = limit + 1,
                    AfterGeneration = pageCursor?.AfterGeneration,
                    AfterObjectId = pageCursor?.AfterObjectId
                },
                cancellationToken)
            .ConfigureAwait(false);
        await RetainedTemporalHistory.EnsureCoversAsync(
            _changeTracker,
            new ResolvedTemporalCheckpoint(TemporalCheckpoint.ForGeneration(resolvedGeneration), resolvedGeneration),
            cancellationToken).ConfigureAwait(false);

        var hasMore = changes.Count > limit;
        var pageCount = hasMore ? limit : changes.Count;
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
                attributes = FilterMaskedAttributes(current, maskedFields, (serviceId, layerId));
            }

            states.Add(new TemporalFeatureState(
                ObjectId: change.ObjectId,
                NetOperation: kind,
                ChangedAtUtc: change.ChangedAt.ToUniversalTime(),
                Attributes: attributes));
        }

        var nextCursor = hasMore && pageCount > 0
            ? EncodeAsOfCursor(throughGeneration, changes[pageCount - 1])
            : null;

        return new TemporalAsOfResult(
            ServiceId: serviceId,
            LayerId: layerId,
            RequestedCursorKind: requestedKind,
            ResolvedGeneration: resolvedGeneration,
            CurrentGeneration: throughGeneration,
            Features: states.ToImmutable())
        {
            HasMore = hasMore,
            NextCursor = nextCursor
        };
    }

    private static AsOfPageCursor? ValidateAsOfRequest(TemporalAsOfRequest request)
    {
        if (request.Generation is not null && request.Timestamp is not null)
        {
            throw new TemporalValidationException(
                "Specify either a generation cursor or a timestamp cursor, not both.");
        }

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

        return ParseAsOfCursor(request.Cursor);
    }

    private static AsOfPageCursor? ParseAsOfCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return null;
        }

        var parts = cursor.Split(':');
        if (parts.Length != 3
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var throughGeneration)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var afterGeneration)
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var afterObjectId))
        {
            throw new TemporalValidationException("Invalid page cursor.");
        }

        return new AsOfPageCursor(throughGeneration, afterGeneration, afterObjectId);
    }

    private static long ResolveAsOfThroughGeneration(
        AsOfPageCursor? cursor,
        long resolvedGeneration,
        long currentGeneration)
    {
        if (cursor is not { } pageCursor)
        {
            return currentGeneration;
        }

        if (pageCursor.ThroughGeneration > currentGeneration
            || resolvedGeneration > pageCursor.ThroughGeneration
            || pageCursor.AfterGeneration <= resolvedGeneration
            || pageCursor.AfterGeneration > pageCursor.ThroughGeneration)
        {
            throw new TemporalValidationException("Invalid page cursor.");
        }

        return pageCursor.ThroughGeneration;
    }

    private static string EncodeAsOfCursor(long throughGeneration, FeatureChange lastChange)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{throughGeneration}:{lastChange.Generation}:{lastChange.ObjectId}");

    private readonly record struct AsOfPageCursor(
        long ThroughGeneration,
        long AfterGeneration,
        long AfterObjectId);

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

        return new ResolvedLayer
        {
            Snapshot = snapshot,
            Service = service,
            Publication = publication,
            Resource = resource!,
            StorageMapping = storageMapping,
            StorageLayerId = storageLayerId,
            IsSourceBacked = ManagedWriteStorage.SourceTableOf(snapshot, publication) is not null
        };
    }

    private static TemporalLayerSecurityTarget ToSecurityTarget(ResolvedLayer resolved, string serviceId, int layerId)
        => new()
        {
            Snapshot = resolved.Snapshot,
            Resource = resolved.Resource,
            Publication = resolved.Publication,
            Service = resolved.Service,
            ServiceId = serviceId,
            LayerId = layerId,
        };

    private IReadOnlyDictionary<string, object?> FilterMaskedAttributes(
        IReadOnlyDictionary<string, object?> attributes,
        ImmutableHashSet<string> maskedFields,
        (string ServiceId, int LayerId) target)
    {
        var hasMasked = false;
        foreach (var key in attributes.Keys)
        {
            if (maskedFields.Contains(key) || _maskingPolicy.IsFieldMasked(target.ServiceId, target.LayerId, key))
            {
                hasMasked = true;
                break;
            }
        }

        if (!hasMasked)
        {
            return attributes;
        }

        var filtered = new Dictionary<string, object?>(attributes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in attributes)
        {
            if (!maskedFields.Contains(key) && !_maskingPolicy.IsFieldMasked(target.ServiceId, target.LayerId, key))
            {
                filtered[key] = value;
            }
        }

        return filtered;
    }

    // Read-only providers (DuckDB, MySQL/MariaDB) register a no-op change tracker so DI activation
    // succeeds; those layers cannot answer history reads even if a temporal column is configured.
    private static bool IsHistoryTrackingTracker(IChangeTracker tracker)
        => tracker is not Honua.Core.Features.FeatureStore.ReadOnlyProviders.NoOpChangeTracker;

    private sealed record ResolvedLayer
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }

        public required MetadataV2Service Service { get; init; }

        public required MetadataV2Layer Publication { get; init; }

        public required MetadataV2Object Resource { get; init; }

        public FeatureStorageMapping? StorageMapping { get; init; }

        public int? StorageLayerId { get; init; }

        public bool IsSourceBacked { get; init; }
    }
}

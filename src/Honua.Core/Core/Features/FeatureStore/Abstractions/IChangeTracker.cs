// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore.Abstractions;

public interface IChangeTracker
{
    async Task<IReadOnlyList<FeatureChange>> GetChangesSinceAsync(
        long sinceGeneration, int[] layerIds, IReadOnlySet<long>? objectIds,
        string excludeOriginReplicaId, CancellationToken cancellationToken = default)
    {
        var changes = await GetChangesSinceAsync(sinceGeneration, layerIds, objectIds, cancellationToken).ConfigureAwait(false);
        return changes.Where(change => !string.Equals(change.OriginReplicaId, excludeOriginReplicaId, StringComparison.Ordinal)).ToList();
    }

    Task<long> GetCurrentGenerationAsync(CancellationToken cancellationToken = default);

    // Highest generation compacted by change-log maintenance; cursors strictly below this value
    // require a full resync rather than an incremental delta.
    Task<long> GetCompactedThroughGenerationAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(0L);

    // Waits for a compaction already in progress, whose result is not visible until it commits.
    Task<long> GetCompactedThroughAfterRunningCompactionAsync(CancellationToken cancellationToken = default)
        => GetCompactedThroughGenerationAsync(cancellationToken);

    // Highest committed generation visible to this transaction, including writes ahead of the
    // download prefix; use only for write/snapshot bookkeeping, never as a resumable download cursor.
    Task<long> GetCommittedGenerationAsync(CancellationToken cancellationToken = default)
        => GetCurrentGenerationAsync(cancellationToken);

    // Never decreases for the layer, and advances once every change to it up to that point has committed.
    // Null when the store keeps no change log, so nothing can name the layer's state.
    Task<long?> GetLayerGenerationAsync(int layerId, CancellationToken cancellationToken = default)
        => Task.FromResult<long?>(null);

    // True when any committed change, including one that later nets out, touched the layer after
    // the generation. The default counts a change to any layer, so it can only over-report.
    async Task<bool> HasLayerChangedSinceAsync(long sinceGeneration, int layerId, CancellationToken cancellationToken = default)
        => await GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false) > sinceGeneration;

    Task<IReadOnlyList<FeatureChange>> GetChangesSinceAsync(
        long sinceGeneration,
        int[] layerIds,
        CancellationToken cancellationToken = default);

    async Task<IReadOnlyList<FeatureChange>> GetChangesSinceAsync(
        long sinceGeneration,
        int[] layerIds,
        IReadOnlySet<long>? objectIds,
        CancellationToken cancellationToken = default)
    {
        if (objectIds is null)
        {
            return await GetChangesSinceAsync(sinceGeneration, layerIds, cancellationToken).ConfigureAwait(false);
        }

        if (objectIds.Count == 0)
        {
            return [];
        }

        var changes = await GetChangesSinceAsync(sinceGeneration, layerIds, cancellationToken).ConfigureAwait(false);
        return changes
            .Where(change => objectIds.Contains(change.ObjectId)
                || change.PublicObjectId is { } publicObjectId && objectIds.Contains(publicObjectId))
            .ToList();
    }

    // Paged readers take at most Limit collapsed changes. A provider that can bound the read in
    // storage overrides this so a long change log never reaches memory whole.
    async Task<IReadOnlyList<FeatureChange>> GetChangesInWindowAsync(
        FeatureChangeWindow window,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.PreserveIndividualChanges)
        {
            throw new NotSupportedException("This change tracker cannot return individual changes.");
        }

        var changes = await GetChangesInWindowAsync(
            window.SinceGeneration, window.ThroughGeneration, window.LayerIds,
            excludeOriginReplicaId: null, cancellationToken).ConfigureAwait(false);
        if (window.AfterGeneration is { } afterGeneration)
        {
            var afterObjectId = window.AfterObjectId ?? -1L;
            changes = changes
                .Where(change => change.Generation > afterGeneration
                    || (change.Generation == afterGeneration && change.ObjectId > afterObjectId))
                .OrderBy(static change => change.Generation)
                .ThenBy(static change => change.ObjectId)
                .ToList();
        }

        return changes.Count <= window.Limit ? changes : [.. changes.Take(window.Limit)];
    }

    async Task<IReadOnlyList<FeatureChange>> GetChangesInWindowAsync(
        long sinceGeneration,
        long throughGeneration,
        int[] layerIds,
        string? excludeOriginReplicaId,
        CancellationToken cancellationToken = default)
    {
        var changes = excludeOriginReplicaId is null
            ? await GetChangesSinceAsync(sinceGeneration, layerIds, cancellationToken).ConfigureAwait(false)
            : await GetChangesSinceAsync(sinceGeneration, layerIds, objectIds: null, excludeOriginReplicaId, cancellationToken).ConfigureAwait(false);
        if (changes.All(change => change.Generation <= throughGeneration))
        {
            return changes;
        }

        throw new NotSupportedException(
            "This change tracker cannot collapse a bounded generation window; override GetChangesInWindowAsync.");
    }
}

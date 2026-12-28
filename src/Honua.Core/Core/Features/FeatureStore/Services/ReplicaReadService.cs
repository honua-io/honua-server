// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;

namespace Honua.Core.Features.FeatureStore.Services;

[RequiresPublishedLayerScope]
internal sealed class ReplicaReadService(IChangeTracker tracker)
{
    internal async Task<ReplicaReadResult?> ReadPageAsync(ReplicaReadPage page, CancellationToken cancellationToken)
    {
        var horizon = await tracker.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
        var position = page.Continuation
            ?? (page.Checkpoint is long checkpoint
                ? new ReplicaPosition(ReplicaReadKind.Delta, horizon, checkpoint)
                : await StartSnapshotAsync(page.Source, horizon, cancellationToken).ConfigureAwait(false));

        if (position.ThroughGeneration > horizon || (!position.IsSnapshot && position.Cursor > position.ThroughGeneration))
        {
            return null;
        }

        if (!position.IsSnapshot && await IsCompactedPastAsync(position, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return position.IsSnapshot
            ? await ReadSnapshotPageAsync(page, position, cancellationToken).ConfigureAwait(false)
            : await ReadDeltaPageAsync(page, position, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ReplicaPosition> StartSnapshotAsync(ReplicaReadSource source, long horizon, CancellationToken cancellationToken)
    {
        var ids = await source.ObjectIds.QueryObjectIdsAsync(source.LayerId, source.Query with
        {
            Limit = 1,
            OrderBy = [new OrderByClause(FieldNames.ObjectId, ascending: false)]
        }, cancellationToken).ConfigureAwait(false);
        return new ReplicaPosition(ReplicaReadKind.Snapshot, horizon, long.MinValue)
        {
            MaximumObjectId = ids.IsDefaultOrEmpty ? long.MinValue : ids[0]
        };
    }

    private static async Task<ReplicaReadResult> ReadSnapshotPageAsync(ReplicaReadPage page,
        ReplicaPosition position, CancellationToken cancellationToken)
    {
        var source = page.Source;
        var result = await source.Pages.QueryPageAsync(source.LayerId, source.Query with
        {
            SqlFilter = new SqlFragment("objectid > @p0 AND objectid <= @p1", [position.Cursor, position.MaximumObjectId]),
            Limit = page.PageSize,
            OrderBy = [OrderByClause.Asc(FieldNames.ObjectId)]
        }, cancellationToken).ConfigureAwait(false);

        var continuation = result.HasMoreResults && result.Items.Length > 0
            ? position with { Cursor = result.Items[^1].Id }
            : (ReplicaPosition?)null;
        return new ReplicaReadResult
        {
            Upserts = result.Items,
            DeletedObjectIds = [],
            Continuation = continuation,
            ThroughGeneration = position.ThroughGeneration
        };
    }

    private async Task<ReplicaReadResult?> ReadDeltaPageAsync(ReplicaReadPage page,
        ReplicaPosition position, CancellationToken cancellationToken)
    {
        var source = page.Source;
        var afterObjectId = position.AfterObjectId;
        var changes = await tracker.GetChangesInWindowAsync(new FeatureChangeWindow
        {
            SinceGeneration = position.DeltaSinceGeneration,
            ThroughGeneration = position.ThroughGeneration,
            LayerIds = [source.LayerId],
            Limit = page.PageSize + 1,
            PreserveIndividualChanges = true,
            AfterGeneration = afterObjectId.HasValue ? position.Cursor : null,
            AfterObjectId = afterObjectId
        }, cancellationToken).ConfigureAwait(false);

        if (await IsCompactedPastAsync(position, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var pageChanges = changes.Take(page.PageSize).GroupBy(change => change.ObjectId)
            .Select(group => group.Last()).ToArray();
        var features = await ReadDeltaUpsertsAsync(source, pageChanges, cancellationToken).ConfigureAwait(false);
        var (upserts, deletedIds) = PartitionDeltaChanges(pageChanges, features);
        var continuation = BuildDeltaContinuation(position, changes, page.PageSize);
        return new ReplicaReadResult
        {
            Upserts = upserts,
            DeletedObjectIds = deletedIds,
            Continuation = continuation,
            ThroughGeneration = position.ThroughGeneration
        };
    }

    private static ReplicaPosition? BuildDeltaContinuation(
        ReplicaPosition position,
        IReadOnlyList<FeatureChange> changes,
        int pageSize)
    {
        if (changes.Count <= pageSize || pageSize <= 0)
        {
            return null;
        }

        var lastChange = changes[pageSize - 1];
        var nextChange = changes[pageSize];
        var sameGeneration = nextChange.Generation == lastChange.Generation;
        return position with
        {
            Cursor = lastChange.Generation,
            MaximumObjectId = sameGeneration ? ReplicaPosition.EncodeDeltaObjectId(lastChange.ObjectId) : 0
        };
    }

    private async Task<bool> IsCompactedPastAsync(ReplicaPosition position, CancellationToken cancellationToken)
    {
        if (position.Cursor <= 0)
        {
            return false;
        }

        var compactedThrough = await tracker.GetCompactedThroughGenerationAsync(cancellationToken).ConfigureAwait(false);
        return position.DeltaSinceGeneration < compactedThrough;
    }

    private static (ImmutableArray<Feature> Upserts, ImmutableArray<long> DeletedIds) PartitionDeltaChanges(
        FeatureChange[] pageChanges, Dictionary<long, Feature> features)
    {
        var upserts = ImmutableArray.CreateBuilder<Feature>();
        var deletedIds = ImmutableArray.CreateBuilder<long>();
        foreach (var change in pageChanges)
        {
            if (features.TryGetValue(change.ObjectId, out var feature))
            {
                upserts.Add(feature);
            }
            else
            {
                deletedIds.Add(change.ObjectId);
            }
        }

        return (upserts.ToImmutable(), deletedIds.ToImmutable());
    }

    private static async Task<Dictionary<long, Feature>> ReadDeltaUpsertsAsync(ReplicaReadSource source,
        FeatureChange[] pageChanges, CancellationToken cancellationToken)
    {
        var upsertIds = pageChanges.Where(change => change.Operation != FeatureChangeOperation.Delete)
            .Select(change => change.ObjectId).ToImmutableArray();
        var features = new Dictionary<long, Feature>();
        if (!upsertIds.IsEmpty)
        {
            var result = await source.Pages.QueryPageAsync(source.LayerId, source.Query with
            {
                Limit = upsertIds.Length,
                ObjectIds = upsertIds
            }, cancellationToken).ConfigureAwait(false);
            features = result.Items.ToDictionary(feature => feature.Id);
        }

        return features;
    }
}

internal readonly record struct ReplicaReadSource
{
    internal required IFeatureReader ObjectIds { get; init; }

    internal required IPagedFeatureReader Pages { get; init; }

    internal required int LayerId { get; init; }

    internal required FeatureQuery Query { get; init; }
}

internal readonly record struct ReplicaReadPage
{
    internal required ReplicaReadSource Source { get; init; }

    internal required int PageSize { get; init; }

    internal ReplicaPosition? Continuation { get; init; }

    internal long? Checkpoint { get; init; }
}

internal sealed record ReplicaReadResult
{
    internal required ImmutableArray<Feature> Upserts { get; init; }

    internal required ImmutableArray<long> DeletedObjectIds { get; init; }

    internal ReplicaPosition? Continuation { get; init; }

    internal required long ThroughGeneration { get; init; }
}

internal enum ReplicaReadKind : byte
{
    Snapshot = 1,
    Delta = 2
}

internal readonly record struct ReplicaPosition(ReplicaReadKind Kind, long ThroughGeneration, long Cursor)
{
    internal long MaximumObjectId { get; init; }

    internal long? AfterObjectId => IsSnapshot ? null : DecodeDeltaObjectId(MaximumObjectId);

    internal long DeltaSinceGeneration => AfterObjectId.HasValue ? Cursor - 1 : Cursor;

    internal bool IsSnapshot => Kind == ReplicaReadKind.Snapshot;

    // Reuses MaximumObjectId (unused for Delta) to preserve object-level continuation inside existing
    // fixed-size page tokens. Zero means unset; non-negative object IDs are shifted by +1.
    internal static long EncodeDeltaObjectId(long objectId)
        => objectId >= 0 && objectId < long.MaxValue ? objectId + 1 : objectId;

    private static long? DecodeDeltaObjectId(long encoded)
        => encoded switch
        {
            0 => null,
            > 0 => encoded - 1,
            _ => encoded
        };
}

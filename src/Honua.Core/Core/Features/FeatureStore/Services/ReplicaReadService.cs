// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;

namespace Honua.Core.Features.FeatureStore.Services;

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
        return new ReplicaReadResult(result.Items, [], continuation, position.ThroughGeneration);
    }

    private async Task<ReplicaReadResult> ReadDeltaPageAsync(ReplicaReadPage page,
        ReplicaPosition position, CancellationToken cancellationToken)
    {
        var source = page.Source;
        var changes = await tracker.GetChangesInWindowAsync(new FeatureChangeWindow
        {
            SinceGeneration = position.Cursor,
            ThroughGeneration = position.ThroughGeneration,
            LayerIds = [source.LayerId],
            Limit = page.PageSize + 1,
            PreserveIndividualChanges = true
        }, cancellationToken).ConfigureAwait(false);
        var lastIndex = Math.Min(changes.Count, page.PageSize) - 1;
        var pageChanges = changes.Take(page.PageSize).GroupBy(change => change.ObjectId)
            .Select(group => group.Last()).ToArray();
        var features = await ReadDeltaUpsertsAsync(source, pageChanges, cancellationToken).ConfigureAwait(false);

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

        var continuation = changes.Count > page.PageSize
            ? position with { Cursor = changes[lastIndex].Generation }
            : (ReplicaPosition?)null;
        return new ReplicaReadResult(upserts.ToImmutable(), deletedIds.ToImmutable(), continuation, position.ThroughGeneration);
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

internal readonly record struct ReplicaReadSource(
    IFeatureReader ObjectIds, IPagedFeatureReader Pages, int LayerId, FeatureQuery Query);

internal readonly record struct ReplicaReadPage(
    ReplicaReadSource Source, int PageSize, ReplicaPosition? Continuation, long? Checkpoint);

internal sealed record ReplicaReadResult(
    ImmutableArray<Feature> Upserts,
    ImmutableArray<long> DeletedObjectIds,
    ReplicaPosition? Continuation,
    long ThroughGeneration);

internal enum ReplicaReadKind : byte
{
    Snapshot = 1,
    Delta = 2
}

internal readonly record struct ReplicaPosition(ReplicaReadKind Kind, long ThroughGeneration, long Cursor)
{
    internal long MaximumObjectId { get; init; }

    internal bool IsSnapshot => Kind == ReplicaReadKind.Snapshot;
}

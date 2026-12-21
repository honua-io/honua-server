// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    // These offset reads already stop after the count in ReadCountThenPageAsync.
    public bool CanResolveEmptyPageFromCount(FeatureQuery query) =>
        query.Offset is > 0 && query.Limit is > 0 && !query.IncludeReadStateToken &&
        CanUseScopedViewportPlan(query) && HasDefaultPlannerOrder(query);

    // ReadCountThenPageAsync counts before paging and recounts if the page
    // disappears. Nearest-neighbor results only report the number returned.
    public bool ReturnsExactEmptyPageTotal(FeatureQuery query) =>
        query.Offset is > 0 && query.Limit is > 0 && !query.IncludeReadStateToken &&
        !IsNearestNeighborQuery(query);

    public async ValueTask<ICountedFeaturePage?> TryOpenCountedPageAsync(
        int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        if (!ShouldReplanOrderedViewport(query))
        {
            return null;
        }

        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        if (!ShouldReplanOrderedViewport(query))
        {
            return null;
        }

        // A bounded count and its page share one admission. Keep the two existing
        // statements independent so no transaction spans a response body write.
        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (connection.Transaction is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        try
        {
            var options = new CountExecutionOptions(CountScope.Standalone, cancellationToken);
            var total = await ExecuteCountOnConnectionAsync(connection, query, options).ConfigureAwait(false);
            // StreamCoreAsync adds the probe in SQL so projections still see the requested page size.
            return new CountedPage(this, query, (connection, total));
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class CountedPage(
        PostgresStorageMappedFeatureReader owner,
        FeatureQuery query,
        (NpgsqlConnectionLease Connection, long Total) page) : ICountedFeaturePage
    {
        private int _claimed;

        public long TotalCount => page.Total;

        public async IAsyncEnumerable<Feature> StreamWithProbeAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _claimed, 1) != 0)
            {
                throw new InvalidOperationException("The counted page has already been consumed or disposed.");
            }

            await using var connection = page.Connection;
            await foreach (var row in owner.StreamCoreAsync(query, connection, cancellationToken).ConfigureAwait(false))
            {
                yield return row;
            }
        }

        // Before enumeration, cancellation or an unused result still owns the
        // lease. After the handoff, the enumerator releases it even on early exit.
        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _claimed, 1) == 0 ? page.Connection.DisposeAsync() : ValueTask.CompletedTask;
    }
}

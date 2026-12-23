// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.LayerUsage;

// Reads never reach past the retention window, so rows that wait for the next sweep are not reported.
internal sealed class LayerUsageHistory(
    ILayerUsageStore store,
    IOptionsMonitor<LayerUsageOptions> options,
    TimeProvider timeProvider)
{
    public async Task<LayerUsageRollupResponse> GetRollupAsync(DateTimeOffset? since, CancellationToken cancellationToken)
    {
        var rollup = await store.GetRollupAsync(ResolveWindow(since), cancellationToken).ConfigureAwait(false);
        return new LayerUsageRollupResponse
        {
            Since = since,
            RetentionDays = options.CurrentValue.EffectiveRetentionDays,
            OldestSampleAt = rollup.OldestSampleAt,
            TotalSampledRequests = rollup.TotalSampledRequests,
            Layers = rollup.Layers,
            LayersTruncated = rollup.LayersTruncated,
        };
    }

    public IAsyncEnumerable<LayerUsageRecord> ReadAsync(DateTimeOffset? since, CancellationToken cancellationToken)
        => store.ReadAsync(ResolveWindow(since), cancellationToken);

    public Task<int> PruneAsync(CancellationToken cancellationToken)
    {
        var current = options.CurrentValue;
        var retention = new LayerUsageRetention(current.KeepSince(timeProvider.GetUtcNow()), current.EffectiveMaxStoredRows);
        return store.PruneAsync(retention, cancellationToken);
    }

    private LayerUsageWindow ResolveWindow(DateTimeOffset? since)
    {
        var now = timeProvider.GetUtcNow();
        var keepSince = options.CurrentValue.KeepSince(now);
        return new LayerUsageWindow(since > keepSince ? since.Value : keepSince, now);
    }
}

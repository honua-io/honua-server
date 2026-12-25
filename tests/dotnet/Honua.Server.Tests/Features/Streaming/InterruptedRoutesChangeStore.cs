// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Events;
using Honua.Server.Features.Streaming;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Streaming;

// Interrupts a refresh of the shared routes once, right after the first read that returned a change.
internal sealed class InterruptedRoutesChangeStore(FakeFeatureChangeEventStore inner, CancellationToken refreshCaller)
    : IFeatureChangeEventStore
{
    private readonly TaskCompletionSource _interrupted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _reads;

    public FeatureStreamRoutabilityGuard? Routes { get; set; }

    public Task Interrupted => _interrupted.Task;

    public Task<long> GetCurrentCursorAsync(CancellationToken cancellationToken = default)
        => inner.GetCurrentCursorAsync(cancellationToken);

    public Task<long> GetOldestRetainedCursorAsync(CancellationToken cancellationToken = default)
        => inner.GetOldestRetainedCursorAsync(cancellationToken);

    public async Task<IReadOnlyList<FeatureChangeEvent>> QueryAsync(
        FeatureChangeEventQuery query,
        CancellationToken cancellationToken = default)
    {
        var changes = await inner.QueryAsync(query, cancellationToken);
        if (changes.Count > 0 && Interlocked.Exchange(ref _reads, 1) == 0)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => Routes!.RefreshAsync(
                _ => ValueTask.FromException<MetadataV2GraphSnapshot>(new TimeoutException()), refreshCaller).AsTask());
            _interrupted.TrySetResult();
        }

        return changes;
    }
}

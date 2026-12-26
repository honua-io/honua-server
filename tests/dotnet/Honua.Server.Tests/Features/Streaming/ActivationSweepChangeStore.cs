// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Events;
using Honua.Server.Features.Streaming;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Streaming;

// Holds the first read at the head that runs while the subscription is active, so that several
// recovery sweeps run between the activation of the subscription and the end of its replay.
internal sealed class ActivationSweepChangeStore(FakeFeatureChangeEventStore inner, TimeSpan hold) : IFeatureChangeEventStore
{
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _held;

    public FeatureStreamSessionManager? Sessions { get; set; }

    public Task Released => _released.Task;

    public Task<long> GetCurrentCursorAsync(CancellationToken cancellationToken = default)
        => inner.GetCurrentCursorAsync(cancellationToken);

    public Task<long> GetOldestRetainedCursorAsync(CancellationToken cancellationToken = default)
        => inner.GetOldestRetainedCursorAsync(cancellationToken);

    public async Task<IReadOnlyList<FeatureChangeEvent>> QueryAsync(
        FeatureChangeEventQuery query,
        CancellationToken cancellationToken = default)
    {
        var head = await inner.GetCurrentCursorAsync(cancellationToken);
        if (query.Cursor == head && HasActiveSubscription() && Interlocked.Exchange(ref _held, 1) == 0)
        {
            await Task.Delay(hold, cancellationToken);
            _released.TrySetResult();
        }

        return await inner.QueryAsync(query, cancellationToken);
    }

    private bool HasActiveSubscription()
        => Sessions is { } sessions
            && sessions.GetSessions().Any(session => sessions.GetActivePollableSubscriptions(session.SessionId).Length > 0);
}

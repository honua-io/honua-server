// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Events;
using Honua.Server.Features.Streaming;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Streaming;

// Fails the first read that starts at the given position, and notes how many subscriptions a
// recovery sweep would serve when the session is cancelled afterwards.
internal sealed class FailingReplayChangeStore(FakeFeatureChangeEventStore inner, long failAt) : IFeatureChangeEventStore
{
    private readonly TaskCompletionSource<int> _sweptAtEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FeatureStreamSessionManager? Sessions { get; set; }

    public Task<int> SweptAtEnd => _sweptAtEnd.Task;

    public Task<long> GetCurrentCursorAsync(CancellationToken cancellationToken = default)
        => inner.GetCurrentCursorAsync(cancellationToken);

    public Task<long> GetOldestRetainedCursorAsync(CancellationToken cancellationToken = default)
        => inner.GetOldestRetainedCursorAsync(cancellationToken);

    public Task<IReadOnlyList<FeatureChangeEvent>> QueryAsync(
        FeatureChangeEventQuery query,
        CancellationToken cancellationToken = default)
    {
        if (query.Cursor != failAt)
        {
            return inner.QueryAsync(query, cancellationToken);
        }

        cancellationToken.Register(() => _sweptAtEnd.TrySetResult(
            Sessions!.GetSessions().Sum(session => Sessions.GetActivePollableSubscriptions(session.SessionId).Length)));
        throw new IOException("The change log could not be read.");
    }
}

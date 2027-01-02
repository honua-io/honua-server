// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Abstractions;

namespace Honua.Core.Features.Operations.Services;

// Two equal calls at the same moment take turns, so the second one finds what the first one filed.
internal sealed class SameRequestTurns(IOperationInstanceStore instances, TimeProvider clock)
{
    internal const string TakenReason = "The same request is being filed by another call; ask again for its proposal.";

    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(100);

    internal async Task<SameRequestTurn?> TakeAsync(string requestHash, CancellationToken cancellationToken)
    {
        var leaseId = "same-request:" + requestHash;
        var owner = Guid.NewGuid().ToString("N");
        var giveUpAt = clock.GetUtcNow() + Timeout;
        while (!await instances.TryAcquireLeaseAsync(leaseId, owner, Duration, cancellationToken).ConfigureAwait(false))
        {
            if (clock.GetUtcNow() >= giveUpAt)
            {
                return null;
            }

            await Task.Delay(RetryDelay, clock, cancellationToken).ConfigureAwait(false);
        }

        return new SameRequestTurn(instances, leaseId, owner);
    }
}

internal sealed class SameRequestTurn(IOperationInstanceStore instances, string leaseId, string owner) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
        => await instances.ReleaseLeaseAsync(leaseId, owner, CancellationToken.None).ConfigureAwait(false);
}

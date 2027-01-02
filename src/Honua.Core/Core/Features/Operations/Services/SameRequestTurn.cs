// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Abstractions;

namespace Honua.Core.Features.Operations.Services;

// Two equal calls at the same moment take turns, so the second one finds what the first one filed.
internal sealed class SameRequestTurn : IAsyncDisposable
{
    internal const string TakenReason = "The same request is being filed by another call; ask again for its proposal.";

    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly IOperationInstanceStore _instances;
    private readonly string _leaseId;
    private readonly string _owner = Guid.NewGuid().ToString("N");

    private SameRequestTurn(IOperationInstanceStore instances, string requestHash)
    {
        _instances = instances;
        _leaseId = "same-request:" + requestHash;
    }

    internal static async Task<SameRequestTurn?> TakeAsync(
        IOperationInstanceStore instances,
        string requestHash,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var turn = new SameRequestTurn(instances, requestHash);
        var giveUpAt = clock.GetUtcNow() + Timeout;
        while (!await instances.TryAcquireLeaseAsync(turn._leaseId, turn._owner, Duration, cancellationToken).ConfigureAwait(false))
        {
            if (clock.GetUtcNow() >= giveUpAt)
            {
                return null;
            }

            await Task.Delay(RetryDelay, clock, cancellationToken).ConfigureAwait(false);
        }

        return turn;
    }

    public async ValueTask DisposeAsync()
        => await _instances.ReleaseLeaseAsync(_leaseId, _owner, CancellationToken.None).ConfigureAwait(false);
}

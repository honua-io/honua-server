// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Coordination;

public sealed record ResourceChange(ILeaseStore Leases, string Resource)
{
    public TimeProvider Clock { get; init; } = TimeProvider.System;
}

// Keeps every other server from changing a resource while a change that spans several statements runs.
// It is a stored lease, so it occupies no connection while held and survives a database failover.
// Work stops after half the lease, which leaves time for a statement already sent before another server may take over.
// A write that ignores WorkToken, such as an undo, must be conditional on what this change stored.
public sealed class ResourceHold : IAsyncDisposable
{
    private static readonly TimeSpan _leaseDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan _workLimit = _leaseDuration / 2;
    private static readonly TimeSpan _waitLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan _releaseTimeout = TimeSpan.FromSeconds(5);

    private readonly ILeaseStore _leases;
    private readonly LeaseClaim _claim;
    private readonly CancellationTokenSource _work;

    private ResourceHold(ILeaseStore leases, LeaseClaim claim, (TimeSpan Remaining, CancellationToken Caller) work)
    {
        _leases = leases;
        _claim = claim;
        _work = CancellationTokenSource.CreateLinkedTokenSource(work.Caller);
        _work.CancelAfter(work.Remaining);
    }

    public CancellationToken WorkToken => _work.Token;

    // Null when another change holds the resource past the wait limit.
    public static async Task<ResourceHold?> TryTakeAsync(ResourceChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentException.ThrowIfNullOrWhiteSpace(change.Resource);
        var claim = new LeaseClaim($"resource-change:{change.Resource}", Guid.NewGuid().ToString("N"));
        for (var waited = TimeSpan.Zero; waited <= _waitLimit; waited += _pollInterval)
        {
            // Measured from before the lease is stored, so a slow call cannot extend the work past the lease.
            var started = change.Clock.GetTimestamp();
            if (await TryStoreAsync(change.Leases, claim, cancellationToken).ConfigureAwait(false))
            {
                var remaining = _workLimit - change.Clock.GetElapsedTime(started);
                if (remaining > TimeSpan.Zero)
                {
                    return new ResourceHold(change.Leases, claim, (remaining, cancellationToken));
                }

                await ReleaseAsync(change.Leases, claim).ConfigureAwait(false);
            }

            await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private static async Task<bool> TryStoreAsync(ILeaseStore leases, LeaseClaim claim, CancellationToken cancellationToken)
    {
        try
        {
            return await leases.TryAcquireAsync(claim, _leaseDuration, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A failed call may still have stored the lease.
            await ReleaseAsync(leases, claim).ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _work.Dispose();
        await ReleaseAsync(_leases, _claim).ConfigureAwait(false);
    }

    private static async Task ReleaseAsync(ILeaseStore leases, LeaseClaim claim)
    {
        using var releasing = new CancellationTokenSource(_releaseTimeout);
        try
        {
            await leases.ReleaseAsync(claim, releasing.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The lease expires by itself.
        }
    }
}

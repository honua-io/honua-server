// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Rendering;

internal sealed class RasterAdmissionLeaseScope : IDisposable, IAsyncDisposable
{
    private readonly IDisposable? _admissionLease;
    private readonly IDisposable? _heavyWorkLease;
    private readonly RasterRenderCapacityLimiter.Lease? _renderLease;
    private int _disposed;

    public RasterAdmissionLeaseScope(
        IDisposable? admissionLease,
        RasterRenderCapacityLimiter.Lease? renderLease,
        IDisposable? heavyWorkLease = null)
    {
        _admissionLease = admissionLease;
        _renderLease = renderLease;
        _heavyWorkLease = heavyWorkLease;
    }

    // Timed admission precedes the renderer so we never wait for a heavy slot while
    // holding a renderer. Fail-fast work needs only a bounded queue position until
    // a renderer is free, then rechecks memory and acquires a real heavy slot.
    internal static async ValueTask<(RasterAdmissionLeaseScope? Lease, int? HeavyRetryAfter)> TryAcquireAsync(
        (RasterRenderCapacityLimiter? Limiter, HeavyWorkAdmissionGate? Gate, IDisposable? PriorLease) resources,
        (string Operation, int Width, int Height) work,
        CancellationToken cancellationToken)
    {
        var (limiter, gate, prior) = resources;
        RasterRenderCapacityLimiter.Lease? render = null;
        IDisposable? heavy = null;
        var transferred = false;
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(work.Operation);
            var immediate = limiter is not null && gate is { CurrentOptions: { Enabled: true, AcquireTimeoutMs: 0 } }
                ? gate
                : null;
            if (immediate is null && gate is not null)
            {
                var decision = await gate.TryAcquireAsync(work.Operation, cancellationToken).ConfigureAwait(false);
                if (!decision.IsAdmitted)
                {
                    return (null, decision.RetryAfterSeconds);
                }

                heavy = decision.Lease;
            }

            if (limiter is not null)
            {
                var result = await limiter.TryAcquireForRenderAsync(
                    (Math.Max(1, work.Width), Math.Max(1, work.Height)),
                    immediate is null ? null : () => immediate.TryReserveWait(work.Operation),
                    cancellationToken).ConfigureAwait(false);
                render = result.Lease;
                if (render is null)
                {
                    return (null, result.HeavyRetryAfter);
                }
            }

            if (immediate is not null)
            {
                var decision = await immediate.TryAcquireImmediatelyAsync(work.Operation, cancellationToken).ConfigureAwait(false);
                if (!decision.IsAdmitted)
                {
                    return (null, decision.RetryAfterSeconds);
                }

                heavy = decision.Lease;
            }

            var scope = new RasterAdmissionLeaseScope(prior, render, heavy);
            transferred = true;
            return (scope, null);
        }
        finally
        {
            if (!transferred)
            {
                Release(prior, render, heavy);
            }
        }
    }

    public static async Task<RasterAdmissionLeaseScope?> TryCombineWithRenderLimiterAsync(
        (RasterRenderCapacityLimiter? Limiter, IDisposable? AdmissionLease, IDisposable? HeavyWorkLease) resources,
        (int Width, int Height) dimensions,
        CancellationToken cancellationToken)
    {
        if (resources.Limiter is null)
        {
            return new RasterAdmissionLeaseScope(resources.AdmissionLease, null, resources.HeavyWorkLease);
        }

        RasterRenderCapacityLimiter.Lease? renderLease;
        try
        {
            renderLease = await resources.Limiter.TryAcquireAsync(
                    Math.Max(1, dimensions.Width),
                    Math.Max(1, dimensions.Height),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            Release(resources.AdmissionLease, null, resources.HeavyWorkLease);
            throw;
        }

        if (renderLease is null)
        {
            Release(resources.AdmissionLease, null, resources.HeavyWorkLease);
            return null;
        }

        return new RasterAdmissionLeaseScope(resources.AdmissionLease, renderLease, resources.HeavyWorkLease);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Release(_admissionLease, _renderLease, _heavyWorkLease);
    }

    private static void Release(IDisposable? prior, RasterRenderCapacityLimiter.Lease? render, IDisposable? heavy)
    {
        // Return heavy capacity before waking a renderer waiter that must acquire it immediately.
        using (prior)
        using (render)
        {
            heavy?.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

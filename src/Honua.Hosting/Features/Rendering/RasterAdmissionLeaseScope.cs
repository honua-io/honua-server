// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;

namespace Honua.Infrastructure.Rendering;

internal sealed class RasterAdmissionLeaseScope : IDisposable, IAsyncDisposable
{
    private readonly IDisposable? _admissionLease;
    private IDisposable? _heavyWorkLease;
    private RasterRenderCapacityLimiter.Lease? _renderLease;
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
        var scope = new RasterAdmissionLeaseScope(resources.PriorLease, null);
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(work.Operation);
            var (limiter, gate, _) = resources;
            var deferHeavy = limiter is not null && gate is { CurrentOptions: { Enabled: true, AcquireTimeoutMs: 0 } };
            if (!deferHeavy && gate is not null)
            {
                var decision = await AcquireTimedAsync(gate, work.Operation, cancellationToken).ConfigureAwait(false);
                if (!decision.IsAdmitted)
                {
                    return (null, decision.RetryAfterSeconds);
                }

                scope._heavyWorkLease = decision.Lease;
            }

            var result = await scope.AcquireRendererAsync(
                (limiter, deferHeavy ? gate : null), work, cancellationToken).ConfigureAwait(false);
            if (!result.Acquired)
            {
                return (null, result.HeavyRetryAfter);
            }

            var acquired = scope;
            scope = null;
            return (acquired, null);
        }
        finally
        {
            scope?.Dispose();
        }
    }

    private static async ValueTask<HeavyWorkAdmissionDecision> AcquireTimedAsync(
        HeavyWorkAdmissionGate gate,
        string operation,
        CancellationToken cancellationToken)
    {
        var trace = new RasterRenderTrace(Activity.Current);
        var started = trace.Start();
        var decision = await gate.TryAcquireAsync(operation, cancellationToken).ConfigureAwait(false);
        trace.Record(RasterRenderTrace.Admission, started);
        return decision;
    }

    private async ValueTask<(bool Acquired, int? HeavyRetryAfter)> AcquireRendererAsync(
        (RasterRenderCapacityLimiter? Limiter, HeavyWorkAdmissionGate? Immediate) resources,
        (string Operation, int Width, int Height) work,
        CancellationToken cancellationToken)
    {
        var (limiter, immediate) = resources;
        if (limiter is null)
        {
            return (true, null);
        }

        var trace = new RasterRenderTrace(Activity.Current);
        var started = trace.Start();
        var result = await limiter.TryAcquireForRenderAsync(
            (Math.Max(1, work.Width), Math.Max(1, work.Height)),
            immediate is null ? null : () => immediate.TryReserveWait(work.Operation),
            cancellationToken).ConfigureAwait(false);
        _renderLease = result.Lease;
        trace.Record(RasterRenderTrace.RendererWait, started);
        if (_renderLease is null)
        {
            return (false, result.HeavyRetryAfter);
        }

        if (immediate is not null)
        {
            started = trace.Start();
            var decision = await immediate.TryAcquireImmediatelyAsync(work.Operation, cancellationToken).ConfigureAwait(false);
            trace.Record(RasterRenderTrace.Admission, started);
            if (!decision.IsAdmitted)
            {
                return (false, decision.RetryAfterSeconds);
            }

            _heavyWorkLease = decision.Lease;
        }

        return (true, null);
    }

    public static async Task<RasterAdmissionLeaseScope?> TryCombineWithRenderLimiterAsync(
        (RasterRenderCapacityLimiter? Limiter, IDisposable? AdmissionLease, IDisposable? HeavyWorkLease) resources,
        (int Width, int Height) dimensions,
        CancellationToken cancellationToken)
    {
        var scope = new RasterAdmissionLeaseScope(resources.AdmissionLease, null, resources.HeavyWorkLease);
        try
        {
            if (resources.Limiter is null ||
                await scope.TryReserveRendererAsync(resources.Limiter, dimensions, cancellationToken).ConfigureAwait(false))
            {
                return scope;
            }
        }
        catch
        {
            scope.Dispose();
            throw;
        }

        scope.Dispose();
        return null;
    }

    internal RasterRenderCapacityLimiter.Lease? RenderLease => _renderLease;

    internal bool HasHeavyWorkLease => _heavyWorkLease is not null;

    // The caller owns this scope throughout preparation and the wait for a renderer.
    internal async ValueTask<bool> TryReserveRendererAsync(
        RasterRenderCapacityLimiter limiter,
        (int Width, int Height) dimensions,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_renderLease is not null)
        {
            throw new InvalidOperationException("Renderer capacity has already been reserved.");
        }

        _renderLease = await limiter.TryAcquireAsync(
            Math.Max(1, dimensions.Width), Math.Max(1, dimensions.Height), cancellationToken).ConfigureAwait(false);
        return _renderLease is not null;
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

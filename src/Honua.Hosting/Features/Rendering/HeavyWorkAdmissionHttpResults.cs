// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Rendering;

internal static class HeavyWorkAdmissionHttpResults
{
    internal static ValueTask<(IDisposable? Lease, IResult? Error)> TryAcquireAsync(
        HttpContext context,
        string operation,
        CancellationToken cancellationToken = default)
        => TryAcquireAsync(context, new HeavyWorkOperation(operation), cancellationToken);

    internal static async ValueTask<(IDisposable? Lease, IResult? Error)> TryAcquireAsync(
        HttpContext context,
        HeavyWorkOperation work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(work.Name);

        var gate = context.RequestServices.GetService<HeavyWorkAdmissionGate>();
        if (gate is null)
        {
            return (null, null);
        }

        var decision = await gate.TryAcquireAsync(work, cancellationToken).ConfigureAwait(false);
        if (decision.IsAdmitted)
        {
            return (decision.Lease, null);
        }

        return (null, new BackpressureHttpResult(BackpressureKind.Saturated, decision.RetryAfterSeconds));
    }

    internal static ValueTask<(IDisposable? Lease, IResult? Error)> TryAcquireWithPriorLeaseAsync(
        HttpContext context,
        string operation,
        (IDisposable? PriorLease, CancellationToken CancellationToken) scope)
        => TryAcquireWithPriorLeaseAsync(context, new HeavyWorkOperation(operation), scope);

    internal static async ValueTask<(IDisposable? Lease, IResult? Error)> TryAcquireWithPriorLeaseAsync(
        HttpContext context,
        HeavyWorkOperation work,
        (IDisposable? PriorLease, CancellationToken CancellationToken) scope)
    {
        try
        {
            var result = await TryAcquireAsync(context, work, scope.CancellationToken).ConfigureAwait(false);
            if (result.Error is not null)
            {
                scope.PriorLease?.Dispose();
            }

            return result;
        }
        catch
        {
            scope.PriorLease?.Dispose();
            throw;
        }
    }

    internal static async ValueTask<(RasterAdmissionLeaseScope? Lease, IResult? Error)> TryAcquireCombinedRenderLeaseAsync(
        HttpContext context,
        (string Operation, int Width, int Height) work,
        (IDisposable? PriorLease, CancellationToken CancellationToken) scope)
    {
        RasterRenderCapacityLimiter? limiter;
        HeavyWorkAdmissionGate? gate;
        try
        {
            limiter = context.RequestServices.GetService<RasterRenderCapacityLimiter>();
            gate = context.RequestServices.GetService<HeavyWorkAdmissionGate>();
        }
        catch
        {
            scope.PriorLease?.Dispose();
            throw;
        }

        // The scope owns the prior lease from here, including on cancellation or failure.
        var (combined, heavyRetryAfter) = await RasterAdmissionLeaseScope.TryAcquireAsync(
            (limiter, gate, scope.PriorLease),
            work,
            scope.CancellationToken).ConfigureAwait(false);
        if (combined is not null)
        {
            return (combined, null);
        }

        if (heavyRetryAfter.HasValue)
        {
            return (null, new BackpressureHttpResult(BackpressureKind.Saturated, heavyRetryAfter));
        }

        return (null, StandardErrorHelpers.CreateServiceUnavailable(
            context,
            RasterRenderCapacityLimiter.CapacityExceededMessage,
            RasterRenderCapacityLimiter.RetryAfterSeconds));
    }
}

internal sealed class BackpressureHttpResult : IResult
{
    private readonly BackpressureKind _kind;
    private readonly int? _retryAfterSeconds;

    internal BackpressureHttpResult(BackpressureKind kind, int? retryAfterSeconds)
    {
        _kind = kind;
        _retryAfterSeconds = retryAfterSeconds;
    }

    public Task ExecuteAsync(HttpContext httpContext)
        => BackpressureResponseWriter.WriteAsync(
            httpContext,
            new BackpressureResponse { Kind = _kind, RetryAfterSeconds = _retryAfterSeconds },
            httpContext.RequestAborted);
}

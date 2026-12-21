// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Admission;

namespace Honua.Infrastructure.Rendering;

internal sealed class RasterAdmissionLeaseScope : IDisposable, IAsyncDisposable
{
    private readonly IDisposable? _admissionLease;
    private readonly IDisposable? _heavyWorkLease;
    private readonly FairShareLease? _renderLease;
    private int _disposed;

    public RasterAdmissionLeaseScope(
        IDisposable? admissionLease,
        FairShareLease? renderLease,
        IDisposable? heavyWorkLease = null)
    {
        _admissionLease = admissionLease;
        _renderLease = renderLease;
        _heavyWorkLease = heavyWorkLease;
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

        FairShareLease? renderLease;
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
            resources.HeavyWorkLease?.Dispose();
            resources.AdmissionLease?.Dispose();
            throw;
        }

        if (renderLease is null)
        {
            resources.HeavyWorkLease?.Dispose();
            resources.AdmissionLease?.Dispose();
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

        _renderLease?.Dispose();
        _heavyWorkLease?.Dispose();
        _admissionLease?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

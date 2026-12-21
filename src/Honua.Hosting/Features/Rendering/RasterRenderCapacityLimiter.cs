// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Admission;

namespace Honua.Infrastructure.Rendering;

internal sealed class RasterRenderCapacityLimiter
{
    internal const string CapacityExceededMessage = "Raster rendering capacity is currently exhausted. Retry later.";
    internal const int RetryAfterSeconds = 1;
    private const int BytesPerPixel = 4;

    // HeavyWorkAdmissionGate sizes concurrency to the host; this limiter bounds the image memory behind it.
    private const int DefaultMaxConcurrentRenders = 16;
    private const long DefaultMaxReservedBytes = 256L * 1024L * 1024L;
    private const int MaxWaitingRenders = 256;
    private static readonly TimeSpan DefaultAcquireTimeout = TimeSpan.FromSeconds(1);

    private readonly FairShareGate _gate;
    private readonly FairShareWait _wait;

    public RasterRenderCapacityLimiter()
        : this(DefaultMaxConcurrentRenders, DefaultMaxReservedBytes, DefaultAcquireTimeout)
    {
    }

    internal RasterRenderCapacityLimiter(
        int maxConcurrentRenders,
        long maxReservedBytes,
        TimeSpan? acquireTimeout = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentRenders);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReservedBytes);
        if (acquireTimeout.HasValue && acquireTimeout.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(acquireTimeout));
        }

        _gate = new FairShareGate(maxConcurrentRenders, maxReservedBytes);
        _wait = new FairShareWait(acquireTimeout ?? DefaultAcquireTimeout, MaxWaitingRenders);
    }

    public ValueTask<FairShareLease?> TryAcquireAsync(int width, int height, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        return _gate.EnterAsync(checked((long)width * height * BytesPerPixel), _wait, cancellationToken);
    }
}

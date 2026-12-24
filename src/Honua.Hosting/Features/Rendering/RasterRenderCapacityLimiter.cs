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

    private readonly long _maxReservedBytes;
    private readonly long _bytesPerRenderer;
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

        _maxReservedBytes = maxReservedBytes;
        _bytesPerRenderer = maxReservedBytes / maxConcurrentRenders;
        _gate = new FairShareGate(maxConcurrentRenders, maxReservedBytes);
        _wait = new FairShareWait(acquireTimeout ?? DefaultAcquireTimeout, MaxWaitingRenders);
    }

    public async ValueTask<Lease?> TryAcquireAsync(int width, int height, CancellationToken cancellationToken)
        => (await TryAcquireForRenderAsync((width, height), null, cancellationToken).ConfigureAwait(false)).Lease;

    internal async ValueTask<(Lease? Lease, int? HeavyRetryAfter)> TryAcquireForRenderAsync(
        (int Width, int Height) size,
        Func<HeavyWorkAdmissionDecision>? reserveWait,
        CancellationToken cancellationToken)
    {
        var estimatedBytes = EstimateRenderBytes(size);
        cancellationToken.ThrowIfCancellationRequested();
        if (estimatedBytes > _maxReservedBytes)
        {
            return (null, null);
        }

        var slot = _gate.TryEnter(estimatedBytes);
        if (slot is null && _wait.Timeout > TimeSpan.Zero)
        {
            using var reservation = reserveWait?.Invoke() ?? HeavyWorkAdmissionDecision.Admitted();
            if (!reservation.IsAdmitted)
            {
                return (null, reservation.RetryAfterSeconds);
            }

            slot = await _gate.EnterAsync(estimatedBytes, _wait, cancellationToken).ConfigureAwait(false);
        }

        return (slot is null ? null : new Lease(this, estimatedBytes, slot), null);
    }

    private static long EstimateRenderBytes((int Width, int Height) size)
    {
        var (width, height) = size;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        return checked((long)width * height * BytesPerPixel);
    }

    internal sealed class Lease(RasterRenderCapacityLimiter owner, long estimatedBytes, FairShareLease slot)
        : IDisposable, IAsyncDisposable
    {
        private readonly WorkCaller? _caller = WorkCaller.Current;
        private int _disposed;

        internal IDisposable? TryReservePointPage(int pageSize)
        {
            if (pageSize is < 1024 or > 65536 || Volatile.Read(ref _disposed) != 0 || WorkCaller.Current != _caller)
            {
                return null;
            }

            // Two doubles per point, including slack for builder growth and the immutable copy.
            var bytes = pageSize * 64L + 1024;
            // Optional reads must leave an equal canvas allowance for the other slots.
            return bytes <= owner._bytesPerRenderer - estimatedBytes ? owner._gate.TryReserveBytes(bytes) : null;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
            slot.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Rendering;

internal class RasterRenderCapacityLimiter : IDisposable
{
    internal const string CapacityExceededMessage = "Raster rendering capacity is currently exhausted. Retry later.";
    internal const int RetryAfterSeconds = 1;
    private const int BytesPerPixel = 4;
    private const int DefaultMaxConcurrentRenders = 4;
    private const long DefaultMaxReservedBytes = 256L * 1024L * 1024L;
    private static readonly TimeSpan DefaultAcquireTimeout = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim _concurrencyGate;
    private readonly long _maxReservedBytes;
    private readonly long _bytesPerRenderer;
    private readonly TimeSpan _acquireTimeout;
    private long _reservedBytes;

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

        _concurrencyGate = new SemaphoreSlim(maxConcurrentRenders, maxConcurrentRenders);
        _maxReservedBytes = maxReservedBytes;
        _bytesPerRenderer = maxReservedBytes / maxConcurrentRenders;
        _acquireTimeout = acquireTimeout ?? DefaultAcquireTimeout;
    }

    public async ValueTask<Lease?> TryAcquireAsync(int width, int height, CancellationToken cancellationToken)
        => (await TryAcquireForRenderAsync((width, height), null, cancellationToken).ConfigureAwait(false)).Lease;

    internal async ValueTask<(Lease? Lease, int? HeavyRetryAfter)> TryAcquireForRenderAsync(
        (int Width, int Height) size,
        Func<HeavyWorkAdmissionDecision>? reserveWait,
        CancellationToken cancellationToken)
    {
        var estimatedBytes = EstimateRenderBytes(size);
        if (estimatedBytes > _maxReservedBytes)
        {
            return (null, null);
        }

        // Only reserve a position if the renderer is actually busy. The reservation ends
        // with the renderer wait, including on timeout or cancellation.
        if (reserveWait is null || !_concurrencyGate.Wait(0, cancellationToken))
        {
            using var reservation = _acquireTimeout > TimeSpan.Zero && reserveWait is not null
                ? reserveWait()
                : HeavyWorkAdmissionDecision.Admitted();
            if (!reservation.IsAdmitted)
            {
                return (null, reservation.RetryAfterSeconds);
            }

            if (!await _concurrencyGate.WaitAsync(_acquireTimeout, cancellationToken).ConfigureAwait(false))
            {
                return (null, null);
            }
        }

        if (!TryReserve(estimatedBytes))
        {
            _concurrencyGate.Release();
            return (null, null);
        }

        return (new Lease(this, estimatedBytes), null);
    }

    private static long EstimateRenderBytes((int Width, int Height) size)
    {
        var (width, height) = size;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        return checked((long)width * height * BytesPerPixel);
    }

    private bool TryReserve(long estimatedBytes)
    {
        while (true)
        {
            var currentReservedBytes = Volatile.Read(ref _reservedBytes);
            var nextReservedBytes = currentReservedBytes + estimatedBytes;
            if (nextReservedBytes > _maxReservedBytes)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _reservedBytes, nextReservedBytes, currentReservedBytes) == currentReservedBytes)
            {
                return true;
            }
        }
    }

    private void Release(long estimatedBytes)
    {
        Interlocked.Add(ref _reservedBytes, -estimatedBytes);
        _concurrencyGate.Release();
    }

    public void Dispose()
    {
        _concurrencyGate.Dispose();
    }

    private sealed class BufferLease(RasterRenderCapacityLimiter owner, long bytes) : IDisposable
    {
        private long _bytes = bytes;

        public void Dispose() => Interlocked.Add(ref owner._reservedBytes, -Interlocked.Exchange(ref _bytes, 0));
    }

    internal sealed class Lease : IDisposable, IAsyncDisposable
    {
        private readonly RasterRenderCapacityLimiter _owner;
        private readonly long _estimatedBytes;
        private int _disposed;

        public Lease(RasterRenderCapacityLimiter owner, long estimatedBytes)
        {
            _owner = owner;
            _estimatedBytes = estimatedBytes;
        }

        internal IDisposable? TryReservePointPage(int pageSize)
        {
            if (pageSize is < 1024 or > 65536 || Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            // Two doubles per point, including slack for builder growth and the immutable copy.
            var bytes = pageSize * 64L + 1024;
            // Optional reads must leave an equal canvas allowance for the other slots.
            return bytes <= _owner._bytesPerRenderer - _estimatedBytes && _owner.TryReserve(bytes)
                ? new BufferLease(_owner, bytes) : null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _owner.Release(_estimatedBytes);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

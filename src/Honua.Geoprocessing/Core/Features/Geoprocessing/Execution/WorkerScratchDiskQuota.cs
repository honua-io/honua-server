// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;

namespace Honua.Geoprocessing.Execution;

internal enum ScratchQuotaScope
{
    Job,
    Worker,
}

internal sealed class ScratchDiskQuotaExceededException(string message, ScratchQuotaScope scope)
    : Exception(message)
{
    public string PublicMessage { get; } = message;

    public ScratchQuotaScope Scope { get; } = scope;

    public bool IsWorkerContention => Scope == ScratchQuotaScope.Worker;
}

internal readonly record struct ScratchQuotaLimits(long MaxWorkerBytes, long MaxJobBytes);

internal sealed record ScratchReservationRequest(string OperationId, long Delta, ScratchQuotaLimits Limits);

internal sealed record GeoprocessingStreamingLimits
{
    public long MaxStreamBytes { get; init; } = DurableFeatureStream.MaximumBytes;

    public int MaxStreamRowBytes { get; init; } = DurableFeatureStream.MaximumLineBytes;

    public int MaxStreamBufferFeatures { get; init; } = 256;

    public long MaxScratchDiskBytesPerWorker { get; init; } = 1024L * 1024L * 1024L;

    public long MaxScratchDiskBytesPerJob { get; init; } = 512L * 1024L * 1024L;

    public int MaxBoundedMaterializationFeatures { get; init; } = ProcessStreamingCatalog.DefaultBoundedFeatures;

    public long MaxBoundedMaterializationBytes { get; init; } = ProcessStreamingCatalog.DefaultBoundedBytes;

    public static GeoprocessingStreamingLimits Default { get; } = new();

    public static GeoprocessingStreamingLimits From(GeoprocessingExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new GeoprocessingStreamingLimits
        {
            MaxStreamBytes = Math.Min(options.MaxStreamBytes, DurableFeatureStream.MaximumBytes),
            MaxStreamRowBytes = Math.Min(options.MaxStreamRowBytes, DurableFeatureStream.MaximumLineBytes),
            MaxStreamBufferFeatures = options.MaxStreamBufferFeatures,
            MaxScratchDiskBytesPerWorker = options.MaxScratchDiskBytesPerWorker,
            MaxScratchDiskBytesPerJob = options.MaxScratchDiskBytesPerJob,
            MaxBoundedMaterializationFeatures = options.MaxBoundedMaterializationFeatures,
            MaxBoundedMaterializationBytes = options.MaxBoundedMaterializationBytes,
        };
    }
}

internal sealed class WorkerScratchDiskQuota
{
    private readonly ConcurrentDictionary<string, BoundedByteCounter> _jobs = new(StringComparer.Ordinal);
    private readonly BoundedByteCounter _activeWorkerBytes = new();

    public long ActiveWorkerBytes => _activeWorkerBytes.Value;

    public long ActiveJobBytes(string operationId)
        => _jobs.TryGetValue(operationId, out var slot) ? slot.Value : 0;

    public JobScratchDiskBudget ForJob(string operationId, GeoprocessingStreamingLimits limits)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(limits);
        return new JobScratchDiskBudget(
            this,
            operationId,
            new ScratchQuotaLimits(limits.MaxScratchDiskBytesPerWorker, limits.MaxScratchDiskBytesPerJob));
    }

    internal void Reserve(ScratchReservationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(request.Delta);
        if (request.Delta == 0)
        {
            return;
        }

        var slot = _jobs.GetOrAdd(request.OperationId, static _ => new BoundedByteCounter());
        if (!slot.TryAdd(request.Delta, request.Limits.MaxJobBytes))
        {
            throw new ScratchDiskQuotaExceededException(
                string.Create(CultureInfo.InvariantCulture,
                    $"Job scratch disk usage exceeds Geoprocessing:Executors:MaxScratchDiskBytesPerJob={request.Limits.MaxJobBytes} bytes."),
                ScratchQuotaScope.Job);
        }

        if (!_activeWorkerBytes.TryAdd(request.Delta, request.Limits.MaxWorkerBytes))
        {
            ReleaseJobSlot(request.OperationId, slot, request.Delta);
            throw new ScratchDiskQuotaExceededException(
                string.Create(CultureInfo.InvariantCulture,
                    $"Worker scratch disk usage exceeds Geoprocessing:Executors:MaxScratchDiskBytesPerWorker={request.Limits.MaxWorkerBytes} bytes."),
                ScratchQuotaScope.Worker);
        }
    }

    internal void Release(string operationId, long delta)
    {
        if (delta <= 0)
        {
            return;
        }

        _activeWorkerBytes.Subtract(delta);
        if (_jobs.TryGetValue(operationId, out var slot))
        {
            ReleaseJobSlot(operationId, slot, delta);
        }
    }

    private void ReleaseJobSlot(string operationId, BoundedByteCounter slot, long delta)
    {
        if (slot.Subtract(delta) <= 0)
        {
            _jobs.TryRemove(new KeyValuePair<string, BoundedByteCounter>(operationId, slot));
        }
    }

    private sealed class BoundedByteCounter
    {
        private long _bytes;

        public long Value => Volatile.Read(ref _bytes);

        public bool TryAdd(long delta, long limit)
        {
            while (true)
            {
                var current = Volatile.Read(ref _bytes);
                if (delta > limit || current > limit - delta)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _bytes, current + delta, current) == current)
                {
                    return true;
                }
            }
        }

        public long Subtract(long delta) => Interlocked.Add(ref _bytes, -delta);
    }
}

internal sealed class JobScratchDiskBudget(
    WorkerScratchDiskQuota quota,
    string operationId,
    ScratchQuotaLimits limits)
{
    public long MaxWorkerBytes => limits.MaxWorkerBytes;

    public long MaxJobBytes => limits.MaxJobBytes;

    public ScratchDiskReservation BeginReservation() => new(this);

    internal void Reserve(long delta) => quota.Reserve(new ScratchReservationRequest(operationId, delta, limits));

    internal void Release(long delta) => quota.Release(operationId, delta);
}

internal sealed class ScratchDiskReservation(JobScratchDiskBudget budget) : IDisposable
{
    private long _reservedBytes;
    private int _disposed;

    public long ReservedBytes => Volatile.Read(ref _reservedBytes);

    public void Reserve(long delta)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (delta <= 0)
        {
            return;
        }

        budget.Reserve(delta);
        Interlocked.Add(ref _reservedBytes, delta);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var reserved = Interlocked.Exchange(ref _reservedBytes, 0);
        if (reserved > 0)
        {
            budget.Release(reserved);
        }
    }
}

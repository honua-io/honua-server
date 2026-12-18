// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using Honua.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Rendering;

internal enum HeavyWorkShedReason
{
    None,
    MemoryPressure,
    ConcurrencyLimit
}

internal readonly record struct HeavyWorkOperation(
    string Name,
    int DefaultAcquireTimeoutMs = HeavyWorkAdmissionOptions.DefaultAcquireTimeoutMs);

internal readonly struct HeavyWorkAdmissionDecision : IDisposable, IAsyncDisposable
{
    private HeavyWorkAdmissionDecision(
        HeavyWorkShedReason shedReason,
        int? retryAfterSeconds,
        IDisposable? lease)
    {
        ShedReason = shedReason;
        RetryAfterSeconds = retryAfterSeconds;
        Lease = lease;
    }

    internal bool IsAdmitted => ShedReason == HeavyWorkShedReason.None;

    internal HeavyWorkShedReason ShedReason { get; }

    internal int? RetryAfterSeconds { get; }

    internal IDisposable? Lease { get; }

    internal static HeavyWorkAdmissionDecision Admitted(IDisposable? lease = null)
        => new(HeavyWorkShedReason.None, null, lease);

    internal static HeavyWorkAdmissionDecision Shed(HeavyWorkShedReason reason, int retryAfterSeconds)
        => new(reason, retryAfterSeconds, null);

    public void Dispose() => Lease?.Dispose();

    public ValueTask DisposeAsync()
    {
        Lease?.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class HeavyWorkAdmissionGate : IDisposable
{
    private const int MinAutoConcurrency = 2;
    private const int MaxAutoConcurrency = 16;
    private const long BytesPerAutoRenderSlot = 512L * 1024L * 1024L;

    private readonly IOptionsMonitor<HeavyWorkAdmissionOptions>? _optionsMonitor;
    private readonly HeavyWorkAdmissionOptions _staticOptions;
    private readonly IMemoryPressureProbe _memoryProbe;
    private readonly HeavyWorkAdmissionTelemetry _telemetry;
    private readonly bool _ownsTelemetry;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly int _maxConcurrency;
    private int _activeOperations;
    private int _waitingOperations;

    [ActivatorUtilitiesConstructor]
    public HeavyWorkAdmissionGate(
        IOptionsMonitor<HeavyWorkAdmissionOptions> optionsMonitor,
        IMemoryPressureProbe memoryProbe,
        HeavyWorkAdmissionTelemetry telemetry)
    {
        _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
        _staticOptions = optionsMonitor.CurrentValue;
        _memoryProbe = memoryProbe ?? throw new ArgumentNullException(nameof(memoryProbe));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));

        _maxConcurrency = ResolveEffectiveConcurrency(
            _staticOptions.MaxConcurrentOperations,
            _memoryProbe.Sample().TotalAvailableMemoryBytes,
            Environment.ProcessorCount);
        _concurrencyGate = new SemaphoreSlim(_maxConcurrency, _maxConcurrency);
    }

    internal HeavyWorkAdmissionGate(
        HeavyWorkAdmissionOptions? options = null,
        IMemoryPressureProbe? memoryProbe = null,
        HeavyWorkAdmissionTelemetry? telemetry = null)
    {
        _staticOptions = options ?? new HeavyWorkAdmissionOptions();
        _memoryProbe = memoryProbe ?? new GcMemoryPressureProbe();
        _ownsTelemetry = telemetry is null;
        _telemetry = telemetry ?? new HeavyWorkAdmissionTelemetry(
            _memoryProbe,
            NullLogger<HeavyWorkAdmissionGate>.Instance);

        _maxConcurrency = ResolveEffectiveConcurrency(
            _staticOptions.MaxConcurrentOperations,
            _memoryProbe.Sample().TotalAvailableMemoryBytes,
            Environment.ProcessorCount);
        _concurrencyGate = new SemaphoreSlim(_maxConcurrency, _maxConcurrency);
    }

    internal int MaxConcurrency => _maxConcurrency;

    internal int ActiveOperations => Volatile.Read(ref _activeOperations);

    internal int WaitingOperations => Volatile.Read(ref _waitingOperations);

    internal HeavyWorkAdmissionOptions CurrentOptions => _optionsMonitor?.CurrentValue ?? _staticOptions;

    internal static int ResolveEffectiveConcurrency(
        int configuredMax,
        long totalAvailableMemoryBytes,
        int processorCount)
    {
        if (configuredMax > 0)
        {
            return configuredMax;
        }

        var cpuBound = Math.Max(MinAutoConcurrency, processorCount * 2);
        if (totalAvailableMemoryBytes <= 0)
        {
            return Math.Clamp(cpuBound, MinAutoConcurrency, MaxAutoConcurrency);
        }

        var memoryBound = (int)Math.Clamp(
            totalAvailableMemoryBytes / BytesPerAutoRenderSlot,
            MinAutoConcurrency,
            MaxAutoConcurrency);
        return Math.Clamp(Math.Min(cpuBound, memoryBound), MinAutoConcurrency, MaxAutoConcurrency);
    }

    public ValueTask<HeavyWorkAdmissionDecision> TryAcquireAsync(
        string operation,
        CancellationToken cancellationToken = default)
        => TryAcquireAsync(new HeavyWorkOperation(operation), cancellationToken);

    internal ValueTask<HeavyWorkAdmissionDecision> TryAcquireAsync(
        HeavyWorkOperation work,
        CancellationToken cancellationToken = default)
    {
        var options = CurrentOptions;
        var timeoutMs = options.ResolveAcquireTimeoutMs(work.DefaultAcquireTimeoutMs);
        return TryAcquireCoreAsync((work.Name, timeoutMs), options, cancellationToken);
    }

    internal ValueTask<HeavyWorkAdmissionDecision> TryAcquireImmediatelyAsync(
        string operation,
        CancellationToken cancellationToken)
    {
        // A renderer is already held. Even if the configured timeout changed while waiting,
        // never wait for a heavy slot while owning a renderer.
        cancellationToken.ThrowIfCancellationRequested();
        return TryAcquireCoreAsync((operation, 0), CurrentOptions, cancellationToken);
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The returned decision owns the wait lease. The caller disposes it when the renderer wait ends.")]
    internal HeavyWorkAdmissionDecision TryReserveWait(string operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        var options = CurrentOptions;
        if (!options.Enabled)
        {
            return HeavyWorkAdmissionDecision.Admitted();
        }

        var memory = _memoryProbe.Sample();
        if (IsMemoryPressured(memory, options))
        {
            return ShedMemoryPressure(operation, memory, options);
        }

        // Never queue on behalf of an already saturated fail-fast operation. Availability
        // is a snapshot only. The caller still has to acquire a real slot before working.
        return _concurrencyGate.CurrentCount > 0 && TryEnterQueue(options) is { } reservation
            ? HeavyWorkAdmissionDecision.Admitted(reservation)
            : ShedConcurrency(operation, options);
    }

    private ValueTask<HeavyWorkAdmissionDecision> TryAcquireCoreAsync(
        (string Operation, int TimeoutMs) work,
        HeavyWorkAdmissionOptions options,
        CancellationToken cancellationToken)
    {
        var (operation, timeoutMs) = work;
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        if (!options.Enabled)
        {
            return ValueTask.FromResult(HeavyWorkAdmissionDecision.Admitted());
        }

        var memory = _memoryProbe.Sample();
        if (IsMemoryPressured(memory, options))
        {
            return ValueTask.FromResult(ShedMemoryPressure(operation, memory, options));
        }

        if (timeoutMs > 0 && cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<HeavyWorkAdmissionDecision>(cancellationToken);
        }

        if (_concurrencyGate.Wait(0, CancellationToken.None))
        {
            return ValueTask.FromResult(AdmitAcquiredSlot(operation, memory));
        }

        return timeoutMs == 0
            ? ValueTask.FromResult(ShedConcurrency(operation, options))
            : TryAcquireWithWaitAsync(work, options, cancellationToken);
    }

    public void Dispose()
    {
        _concurrencyGate.Dispose();
        if (_ownsTelemetry)
        {
            _telemetry.Dispose();
        }
    }

    private static bool IsMemoryPressured(MemoryPressureSnapshot memory, HeavyWorkAdmissionOptions options)
        => memory.HasMemoryLimit && memory.LoadRatio >= options.MemoryHighWaterMarkRatio;

    private WaitLease? TryEnterQueue(HeavyWorkAdmissionOptions options)
    {
        var queueLimit = options.MaxQueuedOperations > 0 ? options.MaxQueuedOperations : _maxConcurrency;
        var waiting = WaitingOperations;
        while (waiting < queueLimit)
        {
            var observed = Interlocked.CompareExchange(ref _waitingOperations, waiting + 1, waiting);
            if (observed == waiting)
            {
                return new WaitLease(this);
            }

            waiting = observed;
        }

        return null;
    }

    private async ValueTask<HeavyWorkAdmissionDecision> TryAcquireWithWaitAsync(
        (string Operation, int TimeoutMs) work,
        HeavyWorkAdmissionOptions options,
        CancellationToken cancellationToken)
    {
        var (operation, timeoutMs) = work;
        bool acquired;
        using (var reservation = TryEnterQueue(options))
        {
            acquired = reservation is not null &&
                await _concurrencyGate.WaitAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
        }

        if (!acquired)
        {
            return ShedConcurrency(operation, options);
        }

        var memory = _memoryProbe.Sample();
        if (IsMemoryPressured(memory, options))
        {
            _concurrencyGate.Release();
            return ShedMemoryPressure(operation, memory, options);
        }

        return AdmitAcquiredSlot(operation, memory);
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Lease ownership is transferred to the returned decision and disposed by the caller.")]
    private HeavyWorkAdmissionDecision AdmitAcquiredSlot(string operation, MemoryPressureSnapshot memory)
    {
        var active = Interlocked.Increment(ref _activeOperations);
        _telemetry.RecordAdmitted(operation, memory, active);
        return HeavyWorkAdmissionDecision.Admitted(new Lease(this, operation));
    }

    private HeavyWorkAdmissionDecision ShedMemoryPressure(
        string operation,
        MemoryPressureSnapshot memory,
        HeavyWorkAdmissionOptions options)
    {
        _telemetry.RecordShedMemoryPressure(
            operation,
            (memory.LoadRatio, options.MemoryHighWaterMarkRatio),
            (ActiveOperations, options.MemoryPressureRetryAfterSeconds));
        return HeavyWorkAdmissionDecision.Shed(
            HeavyWorkShedReason.MemoryPressure,
            options.MemoryPressureRetryAfterSeconds);
    }

    private HeavyWorkAdmissionDecision ShedConcurrency(string operation, HeavyWorkAdmissionOptions options)
    {
        _telemetry.RecordShedConcurrency(
            operation,
            (ActiveOperations, _maxConcurrency),
            options.RetryAfterSeconds);
        return HeavyWorkAdmissionDecision.Shed(
            HeavyWorkShedReason.ConcurrencyLimit,
            options.RetryAfterSeconds);
    }

    private void Release(string operation)
    {
        Interlocked.Decrement(ref _activeOperations);
        _telemetry.RecordCompleted(operation);
        _concurrencyGate.Release();
    }

    private sealed class WaitLease(HeavyWorkAdmissionGate owner) : IDisposable
    {
        private HeavyWorkAdmissionGate? _owner = owner;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is { } gate)
            {
                Interlocked.Decrement(ref gate._waitingOperations);
            }
        }
    }

    private sealed class Lease : IDisposable
    {
        private readonly HeavyWorkAdmissionGate _owner;
        private readonly string _operation;
        private int _disposed;

        public Lease(HeavyWorkAdmissionGate owner, string operation)
        {
            _owner = owner;
            _operation = operation;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _owner.Release(_operation);
        }
    }
}

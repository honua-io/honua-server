// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Honua.Infrastructure.Rendering;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Rendering;

public sealed class ConcurrencySizingCase
{
    public int ConfiguredMax { get; init; }

    public long AvailableBytes { get; init; }

    public int ProcessorCount { get; init; }

    public int Expected { get; init; }
}

internal sealed class FakeMemoryPressureProbe : IMemoryPressureProbe
{
    private long _memoryLoadBytes;
    private int _sampleCount;
    private readonly long _totalAvailableMemoryBytes;

    public FakeMemoryPressureProbe(long memoryLoadBytes, long totalAvailableMemoryBytes)
    {
        _memoryLoadBytes = memoryLoadBytes;
        _totalAvailableMemoryBytes = totalAvailableMemoryBytes;
    }

    public void SetLoadRatio(double ratio)
        => Interlocked.Exchange(ref _memoryLoadBytes, (long)(_totalAvailableMemoryBytes * ratio));

    public int SampleCount => Volatile.Read(ref _sampleCount);

    public MemoryPressureSnapshot Sample()
    {
        Interlocked.Increment(ref _sampleCount);
        return new(Volatile.Read(ref _memoryLoadBytes), _totalAvailableMemoryBytes);
    }
}

internal sealed class HeavyWorkBurstHarness
{
    private readonly HeavyWorkAdmissionGate _gate;
    private readonly int _targetConcurrency;
    private readonly TaskCompletionSource _releaseBarrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _allTargetWorkersEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _enteredCount;
    private int _active;
    private int _peakActive;
    private int _admittedCount;
    private int _shedCount;

    public HeavyWorkBurstHarness(HeavyWorkAdmissionGate gate, int targetConcurrency)
    {
        _gate = gate;
        _targetConcurrency = targetConcurrency;
    }

    public int PeakActive => Volatile.Read(ref _peakActive);

    public int AdmittedCount => Volatile.Read(ref _admittedCount);

    public int ShedCount => Volatile.Read(ref _shedCount);

    public async Task RunAsync(int totalRequests)
    {
        var tasks = Enumerable.Range(0, totalRequests)
            .Select(_ => ExecuteWorkerAsync())
            .ToArray();

        await _allTargetWorkersEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _releaseBarrier.TrySetResult();
        await Task.WhenAll(tasks);
    }

    private async Task ExecuteWorkerAsync()
    {
        await Task.Yield();
        await using var decision = await _gate.TryAcquireAsync("mapserver.export");
        if (!decision.IsAdmitted)
        {
            Interlocked.Increment(ref _shedCount);
            return;
        }

        Interlocked.Increment(ref _admittedCount);
        var current = Interlocked.Increment(ref _active);
        UpdatePeak(current);

        if (Interlocked.Increment(ref _enteredCount) >= _targetConcurrency)
        {
            _allTargetWorkersEntered.TrySetResult();
        }

        await _releaseBarrier.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Interlocked.Decrement(ref _active);
    }

    private void UpdatePeak(int candidate)
    {
        int current;
        while ((current = Volatile.Read(ref _peakActive)) < candidate)
        {
            if (Interlocked.CompareExchange(ref _peakActive, candidate, current) == current)
            {
                return;
            }
        }
    }
}

internal sealed class IsolatedMeterFactory : IMeterFactory
{
    private readonly ConcurrentBag<Meter> _meters = new();

    public bool OwnsMeter(Meter meter) => _meters.Contains(meter);

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(options);
        _meters.Add(meter);
        return meter;
    }

    public void Dispose()
    {
        foreach (var meter in _meters)
        {
            meter.Dispose();
        }
    }
}

internal sealed class HeavyWorkMetricRecorder : IDisposable
{
    private readonly MeterListener _listener;
    private readonly ConcurrentBag<string> _shedReasons = new();
    private long _admitted;
    private int _activeDelta;
    private double _observedMemoryRatio = -1d;

    public HeavyWorkMetricRecorder(IsolatedMeterFactory meterFactory)
    {
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, activeListener) =>
            {
                if (meterFactory.OwnsMeter(instrument.Meter))
                {
                    activeListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        AttachCallbacks();
        _listener.Start();
    }

    public long AdmittedCount => Interlocked.Read(ref _admitted);

    public int ActiveDelta => Volatile.Read(ref _activeDelta);

    public double ObservedMemoryRatio => Volatile.Read(ref _observedMemoryRatio);

    public IReadOnlyCollection<string> ShedReasons => _shedReasons;

    public void Observe() => _listener.RecordObservableInstruments();

    public void Dispose() => _listener.Dispose();

    private void AttachCallbacks()
    {
        _listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            if (instrument.Name == HeavyWorkAdmissionTelemetry.AdmittedMetricName)
            {
                Interlocked.Add(ref _admitted, measurement);
            }
            else if (instrument.Name == HeavyWorkAdmissionTelemetry.ShedMetricName)
            {
                _shedReasons.Add(ExtractReasonTag(tags));
            }
        });
        _listener.SetMeasurementEventCallback<int>((instrument, measurement, _, _) =>
        {
            if (instrument.Name == HeavyWorkAdmissionTelemetry.ActiveConcurrencyMetricName)
            {
                Interlocked.Add(ref _activeDelta, measurement);
            }
        });
        _listener.SetMeasurementEventCallback<double>((instrument, measurement, _, _) =>
        {
            if (instrument.Name == HeavyWorkAdmissionTelemetry.MemoryLoadRatioMetricName)
            {
                Volatile.Write(ref _observedMemoryRatio, measurement);
            }
        });
    }

    private static string ExtractReasonTag(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        foreach (var tag in tags)
        {
            if (string.Equals(tag.Key, "reason", StringComparison.Ordinal))
            {
                return tag.Value?.ToString() ?? string.Empty;
            }
        }

        return string.Empty;
    }
}

internal static class HeavyWorkTestLogger
{
    internal static ILogger<HeavyWorkAdmissionGate> Create()
    {
        var logger = Substitute.For<ILogger<HeavyWorkAdmissionGate>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
    }

    internal static IReadOnlyList<int> GetEventIds(ILogger<HeavyWorkAdmissionGate> logger)
        => logger.ReceivedCalls()
            .Where(call => string.Equals(call.GetMethodInfo().Name, nameof(ILogger.Log), StringComparison.Ordinal))
            .Select(call => ((EventId)call.GetArguments()[1]!).Id)
            .ToArray();
}

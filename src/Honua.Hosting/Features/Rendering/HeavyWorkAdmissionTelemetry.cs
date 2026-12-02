// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Rendering;

internal sealed class HeavyWorkAdmissionTelemetry : IDisposable
{
    internal const string AdmittedMetricName = "honua_heavy_work_admitted_total";
    internal const string ShedMetricName = "honua_heavy_work_shed_total";
    internal const string ActiveConcurrencyMetricName = "honua_heavy_work_active_concurrency";
    internal const string MemoryLoadRatioMetricName = "honua_heavy_work_memory_load_ratio";

    private readonly Meter? _ownedMeter;
    private readonly Counter<long> _admittedCounter;
    private readonly Counter<long> _shedCounter;
    private readonly UpDownCounter<int> _activeConcurrencyCounter;
    private readonly ObservableGauge<double> _memoryLoadRatioGauge;
    private readonly ILogger<HeavyWorkAdmissionGate> _logger;
    private int _isShedding;

    public HeavyWorkAdmissionTelemetry(
        IMemoryPressureProbe memoryProbe,
        ILogger<HeavyWorkAdmissionGate> logger,
        IMeterFactory? meterFactory = null)
    {
        ArgumentNullException.ThrowIfNull(memoryProbe);
        ArgumentNullException.ThrowIfNull(logger);

        _logger = logger;
        var meter = meterFactory?.Create(HonuaTelemetry.ServiceName);
        if (meter is null)
        {
            _ownedMeter = new Meter(HonuaTelemetry.ServiceName);
            meter = _ownedMeter;
        }

        _admittedCounter = meter.CreateCounter<long>(
            AdmittedMetricName,
            unit: null,
            description: "Total heavy rendering and raster decode operations admitted");

        _shedCounter = meter.CreateCounter<long>(
            ShedMetricName,
            unit: null,
            description: "Total heavy rendering and raster decode operations shed due to memory pressure or concurrency limits");

        _activeConcurrencyCounter = meter.CreateUpDownCounter<int>(
            ActiveConcurrencyMetricName,
            unit: null,
            description: "Currently active heavy rendering and raster decode operations");

        _memoryLoadRatioGauge = meter.CreateObservableGauge<double>(
            MemoryLoadRatioMetricName,
            observeValue: () => memoryProbe.Sample().LoadRatio,
            unit: null,
            description: "Current GC memory load ratio relative to container available memory");
    }

    internal void RecordAdmitted(string operation, MemoryPressureSnapshot memory, int activeConcurrency)
    {
        var tags = new TagList
        {
            { "operation", operation }
        };
        _admittedCounter.Add(1, tags);
        _activeConcurrencyCounter.Add(1, tags);

        if (Interlocked.Exchange(ref _isShedding, 0) == 1)
        {
            HeavyWorkAdmissionLog.AdmissionRecovered(
                _logger,
                operation,
                memory.LoadRatio * 100d,
                activeConcurrency);
        }
    }

    internal void RecordCompleted(string operation)
    {
        var tags = new TagList
        {
            { "operation", operation }
        };
        _activeConcurrencyCounter.Add(-1, tags);
    }

    internal void RecordShedMemoryPressure(
        string operation,
        (double LoadRatio, double ThresholdRatio) memoryRatios,
        (int ActiveConcurrency, int RetryAfterSeconds) state)
    {
        Interlocked.Exchange(ref _isShedding, 1);
        var tags = new TagList
        {
            { "operation", operation },
            { "reason", "memory_pressure" }
        };
        _shedCounter.Add(1, tags);

        HeavyWorkAdmissionLog.RequestShedMemoryPressure(
            _logger,
            operation,
            memoryRatios.LoadRatio * 100d,
            memoryRatios.ThresholdRatio * 100d,
            state.ActiveConcurrency,
            state.RetryAfterSeconds);
    }

    internal void RecordShedConcurrency(
        string operation,
        (int ActiveConcurrency, int MaxConcurrency) concurrency,
        int retryAfterSeconds)
    {
        Interlocked.Exchange(ref _isShedding, 1);
        var tags = new TagList
        {
            { "operation", operation },
            { "reason", "concurrency_limit" }
        };
        _shedCounter.Add(1, tags);

        HeavyWorkAdmissionLog.RequestShedConcurrency(
            _logger,
            operation,
            concurrency.ActiveConcurrency,
            concurrency.MaxConcurrency,
            retryAfterSeconds);
    }

    public void Dispose()
    {
        GC.KeepAlive(_memoryLoadRatioGauge);
        _ownedMeter?.Dispose();
    }
}

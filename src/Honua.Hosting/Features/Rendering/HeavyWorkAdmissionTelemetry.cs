// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Rendering;

internal sealed class HeavyWorkAdmissionTelemetry : IDisposable
{
    internal const string AdmittedMetricName = "honua_heavy_work_admitted_total";
    internal const string ShedMetricName = "honua_heavy_work_shed_total";
    internal const string ActiveConcurrencyMetricName = "honua_heavy_work_active_concurrency";
    internal const string MemoryLoadRatioMetricName = "honua_heavy_work_memory_load_ratio";

    private readonly Meter _meter;
    private readonly bool _ownsMeter;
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
        _ownsMeter = meterFactory is null;
        _meter = meterFactory is not null
            ? meterFactory.Create(HonuaTelemetry.ServiceName, HonuaTelemetry.ServiceVersion)
            : new Meter(HonuaTelemetry.ServiceName, HonuaTelemetry.ServiceVersion);

        _admittedCounter = _meter.CreateCounter<long>(
            AdmittedMetricName,
            unit: null,
            description: "Total heavy rendering and raster decode operations admitted");

        _shedCounter = _meter.CreateCounter<long>(
            ShedMetricName,
            unit: null,
            description: "Total heavy rendering and raster decode operations shed due to memory pressure or concurrency limits");

        _activeConcurrencyCounter = _meter.CreateUpDownCounter<int>(
            ActiveConcurrencyMetricName,
            unit: null,
            description: "Currently active heavy rendering and raster decode operations");

        _memoryLoadRatioGauge = _meter.CreateObservableGauge<double>(
            MemoryLoadRatioMetricName,
            observeValue: () => memoryProbe.Sample().LoadRatio,
            unit: null,
            description: "Current physical memory load ratio relative to container available memory");
    }

    internal void RecordAdmitted(string operation, MemoryPressureSnapshot memory, int activeConcurrency)
    {
        var tags = new TagList
        {
            { "operation", operation }
        };
        _admittedCounter.Add(1, tags);
        _activeConcurrencyCounter.Add(1, tags);

        if (Interlocked.Exchange(ref _isShedding, 0) == 1 && _logger.IsEnabled(LogLevel.Information))
        {
            var details = string.Create(
                CultureInfo.InvariantCulture,
                $"memoryLoadPercent={memory.LoadRatio * 100d:F1}%, active={activeConcurrency}");
            HeavyWorkAdmissionLog.AdmissionRecovered(_logger, operation, details);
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

        if (_logger.IsEnabled(LogLevel.Warning))
        {
            var details = string.Create(
                CultureInfo.InvariantCulture,
                $"{memoryRatios.LoadRatio * 100d:F1}% >= {memoryRatios.ThresholdRatio * 100d:F1}%, active={state.ActiveConcurrency}, retryAfter={state.RetryAfterSeconds}s");
            HeavyWorkAdmissionLog.RequestShedMemoryPressure(_logger, operation, details);
        }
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

        if (_logger.IsEnabled(LogLevel.Warning))
        {
            var details = string.Create(
                CultureInfo.InvariantCulture,
                $"active={concurrency.ActiveConcurrency}/{concurrency.MaxConcurrency}, retryAfter={retryAfterSeconds}s");
            HeavyWorkAdmissionLog.RequestShedConcurrency(_logger, operation, details);
        }
    }

    public void Dispose()
    {
        GC.KeepAlive(_memoryLoadRatioGauge);
        if (_ownsMeter)
        {
            _meter.Dispose();
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Tests.Features.Infrastructure.Monitoring;

public sealed class FeatureGeometryOmissionMetricsTests
{
    [UnitTest]
    public void RecordOmitted_PositiveCount_IncrementsPerLayerCounterAndLogsWarning()
    {
        var layerId = $"layer-{Guid.NewGuid():N}";
        var recorded = new List<(long Value, string? LayerId)>();
        using var listener = CreateListener(layerId, recorded);
        var logger = new CapturingLogger();

        FeatureGeometryOmissionMetrics.RecordOmitted(logger, layerId, omittedCount: 3, outputSrid: 3857);

        recorded.Should().ContainSingle().Which.Should().Be((3L, layerId));
        var entry = logger.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Warning);
        entry.EventId.Id.Should().Be(7146);
        entry.Message.Should().Contain("3").And.Contain(layerId).And.Contain("3857");
    }

    [UnitTest]
    public void RecordOmitted_ZeroOrNegativeCount_DoesNotEmitMetricOrLog()
    {
        var layerId = $"layer-{Guid.NewGuid():N}";
        var recorded = new List<(long Value, string? LayerId)>();
        using var listener = CreateListener(layerId, recorded);
        var logger = new CapturingLogger();

        FeatureGeometryOmissionMetrics.RecordOmitted(logger, layerId, omittedCount: 0, outputSrid: 4326);
        FeatureGeometryOmissionMetrics.RecordOmitted(logger, layerId, omittedCount: -1, outputSrid: 4326);

        recorded.Should().BeEmpty();
        logger.Entries.Should().BeEmpty();
    }

    [UnitTest]
    public void RecordOmitted_BlankLayerId_NormalizesToUnknown()
    {
        var recorded = new List<(long Value, string? LayerId)>();
        using var listener = CreateListener("unknown", recorded);
        var logger = new CapturingLogger();

        FeatureGeometryOmissionMetrics.RecordOmitted(logger, "   ", omittedCount: 1, outputSrid: 4326);

        recorded.Should().Contain(entry => entry.Value == 1L && entry.LayerId == "unknown");
        var log = logger.Entries.Should().ContainSingle().Subject;
        log.Level.Should().Be(LogLevel.Warning);
        log.Message.Should().Contain("unknown");
    }

    private static MeterListener CreateListener(string expectedLayerId, List<(long Value, string? LayerId)> recorded)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == FeatureGeometryOmissionMetrics.MeterName &&
                    instrument.Name == FeatureGeometryOmissionMetrics.OmittedCounterName)
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            string? layerTag = null;
            foreach (var tag in tags)
            {
                if (tag.Key == FeatureGeometryOmissionMetrics.LayerIdTag)
                {
                    layerTag = tag.Value as string;
                    break;
                }
            }

            if (string.Equals(layerTag, expectedLayerId, StringComparison.Ordinal))
            {
                lock (recorded)
                {
                    recorded.Add((measurement, layerTag));
                }
            }
        });
        listener.Start();
        return listener;
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, eventId, formatter(state, exception)));
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Core.Tests.Features.Infrastructure.Monitoring;

public sealed class FeatureGeometryOmissionMetricsTests
{
    [UnitTest]
    public void RecordOmitted_PositiveCount_IncrementsPerLayerCounterAndLogsWarning()
    {
        var layerId = $"layer-{Guid.NewGuid():N}";
        var recorded = new List<(long Value, string? LayerId)>();
        using var listener = CreateListener(layerId, recorded);
        var logger = CreateEnabledLogger();

        FeatureGeometryOmissionMetrics.RecordOmitted(logger, new GeometryOmissionReport(layerId, OmittedCount: 3, OutputSrid: 3857));

        recorded.Should().ContainSingle().Which.Should().Be((3L, layerId));
        logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Is<EventId>(id => id.Id == 7146),
            Arg.Is<object>(state => state.ToString()!.Contains("3 feature(s)", StringComparison.Ordinal)
                && state.ToString()!.Contains(layerId, StringComparison.Ordinal)
                && state.ToString()!.Contains("3857", StringComparison.Ordinal)),
            null,
            Arg.Any<Func<object, Exception?, string>>());
    }

    [UnitTest]
    public void RecordOmitted_ZeroOrNegativeCount_DoesNotEmitMetricOrLog()
    {
        var layerId = $"layer-{Guid.NewGuid():N}";
        var recorded = new List<(long Value, string? LayerId)>();
        using var listener = CreateListener(layerId, recorded);
        var logger = CreateEnabledLogger();

        FeatureGeometryOmissionMetrics.RecordOmitted(logger, new GeometryOmissionReport(layerId, OmittedCount: 0, OutputSrid: 4326));
        FeatureGeometryOmissionMetrics.RecordOmitted(logger, new GeometryOmissionReport(layerId, OmittedCount: -1, OutputSrid: 4326));

        recorded.Should().BeEmpty();
        logger.DidNotReceiveWithAnyArgs().Log(default, default, default(object)!, default, default!);
    }

    [UnitTest]
    public void RecordOmitted_BlankLayerId_NormalizesToUnknown()
    {
        var recorded = new List<(long Value, string? LayerId)>();
        using var listener = CreateListener("unknown", recorded);
        var logger = CreateEnabledLogger();

        FeatureGeometryOmissionMetrics.RecordOmitted(logger, new GeometryOmissionReport("   ", OmittedCount: 1, OutputSrid: 4326));

        recorded.Should().Contain(entry => entry.Value == 1L && entry.LayerId == "unknown");
        logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Is<EventId>(id => id.Id == 7146),
            Arg.Is<object>(state => state.ToString()!.Contains("unknown", StringComparison.Ordinal)),
            null,
            Arg.Any<Func<object, Exception?, string>>());
    }

    private static ILogger CreateEnabledLogger()
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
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
}

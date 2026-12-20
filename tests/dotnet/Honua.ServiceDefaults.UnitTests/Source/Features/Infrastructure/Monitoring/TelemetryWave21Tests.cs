// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class TelemetryWave21Tests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void SpanSanitizingProcessor_UrlQueryAndDisplayName_RedactsQueryCredentials()
    {
        using var processor = new Extensions.SpanSanitizingProcessor(new TracingOptions());
        using var activity = new Activity("GET /query?token=displaySecret&where=1=1");
        activity.SetTag("url.query", "?api_key=querySecret&where=1=1");

        processor.OnEnd(activity);

        var query = activity.GetTagItem("url.query") as string;
        Assert.DoesNotContain("querySecret", query, StringComparison.Ordinal);
        Assert.Contains("where=1=1", query, StringComparison.Ordinal);
        Assert.DoesNotContain("displaySecret", activity.DisplayName, StringComparison.Ordinal);
        Assert.Contains("where=1=1", activity.DisplayName, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void SpanSanitizingProcessor_BareUrlQueryWithoutLeadingQuestion_RedactsCredentials()
    {
        using var processor = new Extensions.SpanSanitizingProcessor(new TracingOptions());
        using var activity = new Activity("http.client");
        activity.SetTag("url.query", "token=bareSecret&layer=1");

        processor.OnEnd(activity);

        var query = activity.GetTagItem("url.query") as string;
        Assert.DoesNotContain("bareSecret", query, StringComparison.Ordinal);
        Assert.Contains("layer=1", query, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void EmitColdStart_PositiveInfinityDuration_DoesNotRecordHistogramSample()
    {
        var recorded = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == LambdaTelemetry.MeterName
                && instrument.Name == "honua.lambda.init_duration_ms")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, measurement, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "function.name" && Equals(tag.Value, "wave21-inf-test"))
                {
                    recorded.Add(measurement);
                }
            }
        });
        listener.Start();

        var context = new LambdaContext("wave21-inf-test", "1", "on-demand", 512);
        LambdaTelemetry.EmitColdStart(context, double.PositiveInfinity);
        LambdaTelemetry.EmitColdStart(context, double.NaN);
        LambdaTelemetry.EmitColdStart(context, 42.0);

        Assert.Equal([42.0], recorded);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ServingLatencyAggregator_HugeWindow_DoesNotOverflowToOneTick()
    {
        var now = 100 * Stopwatch.Frequency;
        var aggregator = new ServingLatencyAggregator(
            TimeSpan.FromDays(365_000),
            samplesPerProtocol: 8,
            timestampProvider: () => now);

        aggregator.Record("FeatureServer", 12.0, statusCode: 200);
        now += 10 * Stopwatch.Frequency;

        var protocol = Assert.Single(aggregator.GetSnapshot().Protocols);
        Assert.Equal(1, protocol.RequestCount);
    }
}

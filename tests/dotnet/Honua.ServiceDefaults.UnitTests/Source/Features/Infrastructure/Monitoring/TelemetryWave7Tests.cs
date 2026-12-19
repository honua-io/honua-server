// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class TelemetryWave7Tests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void SanitizeTelemetryText_AuthorizationBasicAndBearer_RedactsCredentials()
    {
        var basic = HonuaTelemetry.SanitizeTelemetryText("Upstream failed: Authorization: Basic dXNlcjpwYXNz");
        var quoted = HonuaTelemetry.SanitizeTelemetryText("Config error: password=\"my secret pass\"");
        var sharePath = HonuaTelemetry.SanitizeTelemetryText(
            "Fetch failed for https://example.com/api/v1/console/share/link/secret-token-123");

        Assert.DoesNotContain("dXNlcjpwYXNz", basic, StringComparison.Ordinal);
        Assert.DoesNotContain("my secret pass", quoted, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token-123", sharePath, StringComparison.Ordinal);

        var quotedAuth = HonuaTelemetry.SanitizeTelemetryText("Header Authorization: \"Basic dXNlcjpwYXNz\"");
        var singleQuotedAuth = HonuaTelemetry.SanitizeTelemetryText("Header authorization='tok-quoted'");
        var jsonAuth = HonuaTelemetry.SanitizeTelemetryText("authorization:\"Basic secret-basic\",next:\"ok\"");
        var schemeQuotedAuth = HonuaTelemetry.SanitizeTelemetryText("Header Authorization: Bearer \"secret-in-quotes\"");

        Assert.DoesNotContain("dXNlcjpwYXNz", quotedAuth, StringComparison.Ordinal);
        Assert.DoesNotContain("tok-quoted", singleQuotedAuth, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-basic", jsonAuth, StringComparison.Ordinal);
        Assert.Contains("next:\"ok\"", jsonAuth, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-in-quotes", schemeQuotedAuth, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void SpanSanitizingProcessor_UrlQueryCredentials_RedactsSecretQueryValues()
    {
        using var processor = new Extensions.SpanSanitizingProcessor(new TracingOptions());
        using var activity = new Activity("http.client");
        activity.SetTag("url.full", "https://example.com/query?f=json&token=secret123&where=1%3D1");
        activity.SetTag("http.url", "https://example.com/query?api_key=key456&layer=1");
        activity.SetTag("http.target", "/query?access_token=tok789&sig=sig000&outFields=*");

        processor.OnEnd(activity);

        var urlFull = activity.GetTagItem("url.full") as string;
        var httpUrl = activity.GetTagItem("http.url") as string;
        var httpTarget = activity.GetTagItem("http.target") as string;

        Assert.DoesNotContain("secret123", urlFull, StringComparison.Ordinal);
        Assert.Contains("where=1%3D1", urlFull, StringComparison.Ordinal);
        Assert.DoesNotContain("key456", httpUrl, StringComparison.Ordinal);
        Assert.Contains("layer=1", httpUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("tok789", httpTarget, StringComparison.Ordinal);
        Assert.DoesNotContain("sig000", httpTarget, StringComparison.Ordinal);
        Assert.Contains("outFields=*", httpTarget, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ServingLatencyAggregator_InfiniteOrNaNDuration_IsIgnored()
    {
        var now = 10 * Stopwatch.Frequency;
        var aggregator = new ServingLatencyAggregator(TimeSpan.FromMinutes(5), samplesPerProtocol: 16, timestampProvider: () => now);

        aggregator.Record("FeatureServer", 12.5, statusCode: 200);
        aggregator.Record("FeatureServer", double.PositiveInfinity, statusCode: 200);
        aggregator.Record("FeatureServer", double.NegativeInfinity, statusCode: 200);
        aggregator.Record("FeatureServer", double.NaN, statusCode: 200);

        var entry = Assert.Single(aggregator.GetSnapshot().Protocols);
        Assert.Equal(1, entry.RequestCount);
        Assert.Equal(12.5, entry.MaxMs);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void RecordServingRequest_PositiveInfinityDuration_IsIgnored()
    {
        var observed = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == HonuaTelemetry.ServiceName
                && instrument.Name == "honua_serving_request_duration_ms")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, measurement, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == HonuaTelemetry.Tags.Protocol
                    && Equals(tag.Value, "Wave7TestProtocol"))
                {
                    observed.Add(measurement);
                }
            }
        });
        listener.Start();

        HonuaTelemetry.RecordServingRequest("Wave7TestProtocol", "query", 200, double.PositiveInfinity);
        HonuaTelemetry.RecordServingRequest("Wave7TestProtocol", "query", 200, double.NaN);
        HonuaTelemetry.RecordServingRequest("Wave7TestProtocol", "query", 200, 15.0);

        Assert.Equal([15.0], observed);
    }
}

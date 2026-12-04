// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text.Json;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Alerts;

public sealed class AlertCloudEventEncoderTests
{
    [UnitTest]
    public void Encode_WritesOneCloudEventWithThePayloadAsJsonData()
    {
        var alertEvent = AlertTestFixtures.CreateAlertEvent(severity: AlertSeverity.Critical);

        using var batch = JsonDocument.Parse(AlertCloudEventEncoder.Encode(alertEvent));

        var cloudEvent = Assert.Single(batch.RootElement.EnumerateArray().ToArray());
        Assert.Equal("1.0", cloudEvent.GetProperty("specversion").GetString());
        Assert.Equal("evt-test-1", cloudEvent.GetProperty("id").GetString());
        Assert.Equal("/honua/alerts/rules/42", cloudEvent.GetProperty("source").GetString());
        Assert.Equal("Honua.Alert.Enter", cloudEvent.GetProperty("type").GetString());
        Assert.Equal(alertEvent.OccurredAt, cloudEvent.GetProperty("time").GetDateTimeOffset());
        Assert.Equal("layers/7/features/100", cloudEvent.GetProperty("subject").GetString());
        Assert.Equal("application/json", cloudEvent.GetProperty("datacontenttype").GetString());
        Assert.Equal("critical", cloudEvent.GetProperty("honuaseverity").GetString());
        Assert.Equal("42", cloudEvent.GetProperty("honuaruleid").GetString());
        Assert.True(cloudEvent.GetProperty("data").GetProperty("test").GetBoolean());
        Assert.False(cloudEvent.TryGetProperty("traceparent", out _));
        Assert.False(cloudEvent.TryGetProperty("tracestate", out _));
    }

    [UnitTest]
    public void Encode_InsideAnActivity_CarriesItsW3CTraceContext()
    {
        using var activity = new Activity("alert-delivery");
        activity.SetIdFormat(ActivityIdFormat.W3C);
        activity.TraceStateString = "honua=alert";
        activity.Start();

        using var batch = JsonDocument.Parse(AlertCloudEventEncoder.Encode(AlertTestFixtures.CreateAlertEvent()));

        var cloudEvent = batch.RootElement[0];
        Assert.Equal(activity.Id, cloudEvent.GetProperty("traceparent").GetString());
        Assert.Equal("honua=alert", cloudEvent.GetProperty("tracestate").GetString());
    }
}

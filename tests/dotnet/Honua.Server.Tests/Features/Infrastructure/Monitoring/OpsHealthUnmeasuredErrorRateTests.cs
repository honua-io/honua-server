// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class OpsHealthUnmeasuredErrorRateTests
{
    [UnitTheory]
    [InlineData("null")]
    [InlineData("0")]
    public void HistoryVitalsPoint_ErrorRate_IsAlwaysWritten(string errorRate)
    {
        var json = $$"""
            {"bucketStart":"2026-07-07T12:00:00+00:00","overallStatus":"Healthy","gpQueueTotal":0,"gpQueueBreakdown":{},
             "dbActiveConnections":0,"cacheHitRatio":0,"errorRate":{{errorRate}}}
            """;
        var typeInfo = OpsObservabilityJsonContext.Default.OpsHealthHistoryVitalsPoint;

        var written = JsonSerializer.Serialize(JsonSerializer.Deserialize(json, typeInfo)!, typeInfo);

        written.Should().Contain($"\"errorRate\":{errorRate}}}");
    }
}

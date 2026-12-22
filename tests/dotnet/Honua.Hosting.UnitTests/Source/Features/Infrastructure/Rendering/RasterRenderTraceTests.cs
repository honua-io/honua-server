// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

public sealed class RasterRenderTraceTests
{
    [UnitTest]
    public void Record_RecordedRequest_AccumulatesWaitOnOneTag()
    {
        using var span = new Activity("map")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
            IsAllDataRequested = true
        };
        span.SetTag(RasterRenderTrace.Read, 1000d);
        var trace = new RasterRenderTrace(span);
        var start = trace.Start();

        var end = trace.Record(RasterRenderTrace.Read, start);

        end.Should().BeGreaterThanOrEqualTo(start);
        span.GetTagItem(RasterRenderTrace.Read).Should().Be(1000d + Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);
        span.TagObjects.Should().ContainSingle();
    }

    [UnitTest]
    public void Add_WorkMeasuredBeforeTheSpan_AccumulatesOnItsPhase()
    {
        using var span = new Activity("map")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
            IsAllDataRequested = true
        };
        var trace = new RasterRenderTrace(span);

        trace.Add(RasterRenderTrace.Style, TimeSpan.FromMilliseconds(3));
        trace.Add(RasterRenderTrace.Style, TimeSpan.FromMilliseconds(4));

        span.GetTagItem(RasterRenderTrace.Style).Should().Be(7d);
    }

    [UnitTest]
    public void Record_MissingOrUnrecordedRequest_SkipsTimingAndTags()
    {
        using var unsampled = new Activity("map") { IsAllDataRequested = true };
        using var propagation = new Activity("map")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
            IsAllDataRequested = false
        };

        foreach (var span in new Activity?[] { null, unsampled, propagation })
        {
            var trace = new RasterRenderTrace(span);
            trace.Start().Should().Be(0);
            trace.Record(RasterRenderTrace.Read, 0).Should().Be(0);
            trace.Add(RasterRenderTrace.Style, TimeSpan.FromMilliseconds(3));
            span?.TagObjects.Should().BeEmpty();
        }
    }
}

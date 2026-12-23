// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text;
using FluentAssertions;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerGeometryHelpersTests
{
    [UnitTest]
    [Operation(Operations.Query)]
    public void TryGetSamplePoints_LargePointArray_ScalesLinearlyWithInputSize()
    {
        var warmup = BuildPointsJson(256);
        ImageServerGeometryHelpers.TryGetSamplePoints(warmup, out var warmupPoints, out _).Should().BeTrue();
        warmupPoints.Should().HaveCount(256);

        var smallJson = BuildPointsJson(10_000);
        var largeJson = BuildPointsJson(40_000);

        var smallWatch = Stopwatch.StartNew();
        ImageServerGeometryHelpers.TryGetSamplePoints(smallJson, out var smallPoints, out _).Should().BeTrue();
        smallWatch.Stop();
        smallPoints.Should().HaveCount(10_000);

        var largeWatch = Stopwatch.StartNew();
        ImageServerGeometryHelpers.TryGetSamplePoints(largeJson, out var largePoints, out _).Should().BeTrue();
        largeWatch.Stop();
        largePoints.Should().HaveCount(40_000);

        // 4x input size scales near 4x linearly (vs ~16x when indexing sequentially).
        var smallMs = Math.Max(smallWatch.Elapsed.TotalMilliseconds, 0.5);
        var largeMs = largeWatch.Elapsed.TotalMilliseconds;
        var ratio = largeMs / smallMs;
        ratio.Should().BeLessThan(8.0, $"10k took {smallMs:F2} ms, 40k took {largeMs:F2} ms");
    }

    private static string BuildPointsJson(int count)
    {
        var sb = new StringBuilder(count * 6 + 16);
        sb.Append("{\"points\":[");
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append("[0,0]");
        }

        sb.Append("]}");
        return sb.ToString();
    }
}

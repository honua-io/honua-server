// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.Ogc.Api.Coverages.Handlers;
using Honua.Protocols.Ogc.Api.Coverages.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.OgcApi.UnitTests.Source.Coverages;

[Protocol(TestProtocols.OgcApiCoverages)]
public sealed class OgcCoveragesWave21Tests
{
    [UnitTest]
    public void BuildCoverageAlternateLink_RepeatedSubsetParameters_PreservesAllValuesAndReplacesFormat()
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?subset=lat(10:20)&subset=lon(30:40)&f=geotiff");

        var link = OgcCoveragesHandler.BuildCoverageAlternateLink(
            context,
            "https://example.test/ogc/coverages/collections/demo/coverage",
            "png");

        var decoded = Uri.UnescapeDataString(link);
        decoded.Should().Contain("subset=lat(10:20)");
        decoded.Should().Contain("subset=lon(30:40)");
        decoded.Should().Contain("f=png");
        decoded.Should().NotContain("f=geotiff");
    }

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData(double.NaN, 1.0)]
    [InlineData(10.0, double.NaN)]
    [InlineData(double.PositiveInfinity, 1.0)]
    [InlineData(10.0, double.PositiveInfinity)]
    [InlineData(0.0, 0.0)]
    [InlineData(-5.0, 1.0)]
    [InlineData(10.0, 0.0)]
    [InlineData(10.0, -1.0)]
    [InlineData(1e308, 1e-10)]
    public void ComputeNativePixels_NonFiniteOrNonPositiveInputs_ReturnsNull(double span, double cellSize)
    {
        ZarrCoverageService.ComputeNativePixels(span, cellSize).Should().BeNull();
    }

    [UnitTest]
    public void ComputeNativePixels_ValidInputs_ReturnsRoundedClampedCount()
    {
        ZarrCoverageService.ComputeNativePixels(10.0, 2.5).Should().Be(4);
        ZarrCoverageService.ComputeNativePixels(0.1, 10.0).Should().Be(1);
    }
}

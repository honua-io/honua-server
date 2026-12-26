// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Core.Tests.Raster.Admission;

public sealed class RasterWorkEstimatorsWave4Tests
{
    [UnitTest]
    public void ForGridRender_MultiBandFloat64_MultipliesDecodedBytesBySampleWidthAndRejectsOverBudget()
    {
        var bytesPerSample = RasterWorkEstimators.ResolveBytesPerSample("64BF");
        bytesPerSample.Should().Be(8);

        var estimate = RasterWorkEstimators.ForGridRender(new GridRenderWorkInput
        {
            Surface = RasterSurface.Wcs,
            Operation = "get-coverage",
            Width = 700,
            Height = 700,
            Bands = 256,
            BytesPerSample = bytesPerSample,
            Sources = 1,
            IncludesDatabaseRead = true
        });

        estimate.DecodedBytes.Should().Be(700L * 700L * 256L * 8L);
        estimate.DbReadBytes.Should().Be(estimate.DecodedBytes);

        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions());
        using var decision = policy.Admit(estimate);
        decision.IsAdmitted.Should().BeFalse();
        decision.StatusCode.Should().Be(413);
        decision.Breach.Should().NotBeNull();
        decision.Breach!.Dimension.Should().Be("maxDecodedBytes");
    }

    // protects=drawing a huge stored tile is refused before it exhausts memory; fails_when=only the stored bytes are
    // counted; no_claim=the time a long expression takes.
    [UnitTest]
    public void ForRenderedCogTile_LargeTileWithManyBands_IsOverBudget()
    {
        var metadata = new CogMetadata(4096, 4096, 8, "uint8", 3857, "NONE", 4096, 4096, [], default, BitsPerSample: 8);
        using var stored = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions()).Admit(RasterWorkEstimators.ForCogTile(metadata, 1));
        using var rendered = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions()).Admit(RasterWorkEstimators.ForRenderedCogTile(metadata, 1, drawnBands: 9));

        stored.IsAdmitted.Should().BeTrue();
        rendered.IsAdmitted.Should().BeFalse();
        rendered.Breach!.Dimension.Should().Be("maxDecodedBytes");
    }

    [UnitTest]
    public void ForGridRender_SingleBandUint8_PreservesDefaultRgbaFloor()
    {
        var estimate = RasterWorkEstimators.ForGridRender(new GridRenderWorkInput
        {
            Surface = RasterSurface.OgcCoverages,
            Operation = "get-coverage",
            Width = 100,
            Height = 100,
            Bands = 1,
            BytesPerSample = RasterWorkEstimators.ResolveBytesPerSample("8BUI"),
            Sources = 1,
            IncludesDatabaseRead = true
        });

        estimate.DecodedBytes.Should().Be(100L * 100L * 4L);
        estimate.DbReadBytes.Should().Be(100L * 100L * 4L);
    }

    [UnitTheory]
    [InlineData("8BUI", 1)]
    [InlineData("8BSI", 1)]
    [InlineData("16BUI", 2)]
    [InlineData("16BSI", 2)]
    [InlineData("32BF", 4)]
    [InlineData("32BUI", 4)]
    [InlineData("64BF", 8)]
    [InlineData("float64", 8)]
    [InlineData(null, 1)]
    [InlineData("", 1)]
    public void ResolveBytesPerSample_MapsPixelTypesAccurately(string? pixelType, int expectedBytes)
    {
        RasterWorkEstimators.ResolveBytesPerSample(pixelType).Should().Be(expectedBytes);
    }
}

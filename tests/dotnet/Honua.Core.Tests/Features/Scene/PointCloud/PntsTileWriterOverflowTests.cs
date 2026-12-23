// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Scene.PointCloud;

namespace Honua.Core.Tests.Features.Scene.PointCloud;

public sealed class PntsTileWriterOverflowTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(143_200_000)]
    [InlineData(120_000_000)]
    [InlineData(119_304_642)]
    public void ComputeBinaryLengths_ColoredCountExceedingBufferLimit_ThrowsInvalidOperationException(int count)
    {
        var act = () => PntsTileWriter.ComputeBinaryLengths(count, hasColor: true);

        act.Should().Throw<InvalidOperationException>().WithMessage("*maximum supported buffer size*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ComputeBinaryLengths_UncoloredCountExceedingBufferLimit_ThrowsInvalidOperationException()
    {
        var act = () => PntsTileWriter.ComputeBinaryLengths(179_000_000, hasColor: false);

        act.Should().Throw<InvalidOperationException>().WithMessage("*maximum supported buffer size*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ComputeBinaryLengths_SmallCount_ReturnsExpectedSizes()
    {
        var (position, feature, batch) = PntsTileWriter.ComputeBinaryLengths(10, hasColor: true);

        position.Should().Be(120);
        feature.Should().Be(150);
        batch.Should().Be(30);
    }
}

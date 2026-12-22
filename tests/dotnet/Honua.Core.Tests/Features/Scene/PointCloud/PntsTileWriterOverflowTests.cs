// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Scene.PointCloud;

namespace Honua.Core.Tests.Features.Scene.PointCloud;

public sealed class PntsTileWriterOverflowTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(143_200_000, true)]
    [InlineData(179_000_000, false)]
    [InlineData(120_000_000, true)]
    [InlineData(119_304_642, true)]
    public void ComputeBinaryLengths_CountExceedingBufferLimit_ThrowsInvalidOperationException(int count, bool hasColor)
    {
        var act = () => PntsTileWriter.ComputeBinaryLengths(count, hasColor);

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

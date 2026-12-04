// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Geometry.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Geometry;

public sealed class VertexDimensionsTests
{
    [UnitTheory]
    [InlineData("[[[-157.5,21.3],[-157.5,21.4,5],[-157.4,21.4],[-157.5,21.3]]]")]
    [InlineData("[[[[0,0],[0,1],[1,1],[0,0]]],[[[5,5,1],[5,6,1],[6,6,1],[5,5,1]]]]")]
    public void MixesZ_GeoJsonPositionsDisagreeingOnZ_ReturnsTrue(string coordinates)
    {
        using var document = JsonDocument.Parse(coordinates);

        VertexDimensions.MixesZ(document.RootElement).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("[[[-157.5,21.3,1],[-157.5,21.4,5],[-157.4,21.4,2],[-157.5,21.3,1]]]")]
    [InlineData("[[[-157.5,21.3],[-157.5,21.4],[-157.4,21.4],[-157.5,21.3]]]")]
    [InlineData("[-157.5,21.3,4]")]
    public void MixesZ_GeoJsonPositionsAgreeingOnZ_ReturnsFalse(string coordinates)
    {
        using var document = JsonDocument.Parse(coordinates);

        VertexDimensions.MixesZ(document.RootElement).Should().BeFalse();
    }
}

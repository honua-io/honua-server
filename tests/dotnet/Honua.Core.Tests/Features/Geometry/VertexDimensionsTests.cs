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
    [InlineData("[[[-157.5,21.3],[-157.5,21.4,5],[-157.4,21.4],[-157.5,21.3]]]", true)]
    [InlineData("[[[[0,0],[0,1],[1,1],[0,0]]],[[[5,5,1],[5,6,1],[6,6,1],[5,5,1]]]]", true)]
    [InlineData("[[[-157.5,21.3,1],[-157.5,21.4,5],[-157.4,21.4,2],[-157.5,21.3,1]]]", false)]
    [InlineData("[[[-157.5,21.3],[-157.5,21.4],[-157.4,21.4],[-157.5,21.3]]]", false)]
    [InlineData("[-157.5,21.3,4]", false)]
    public void MixesZ_GeoJsonPositions_DetectsVerticesThatDisagreeOnZ(string coordinates, bool expected)
    {
        using var document = JsonDocument.Parse(coordinates);

        VertexDimensions.MixesZ(document.RootElement).Should().Be(expected);
    }
}

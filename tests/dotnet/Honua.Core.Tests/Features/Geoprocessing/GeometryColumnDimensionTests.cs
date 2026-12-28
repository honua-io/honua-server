// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Geoprocessing;

public sealed class GeometryColumnDimensionTests
{
    [UnitTheory]
    [InlineData(1u, "XY")]
    [InlineData(1001u, "XYZ")]
    [InlineData(2001u, "XYM")]
    [InlineData(3001u, "XYZM")]
    [InlineData(0x80000001u, "XYZ")]
    [InlineData(0x40000001u, "XYM")]
    [InlineData(0xC0000001u, "XYZM")]
    public void ReadOrdinateMask_IsoAndEwkbCodes_ReportsExpectedDimensions(uint typeCode, string dimensions)
    {
        var littleEndian = new byte[5];
        littleEndian[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(littleEndian.AsSpan(1), typeCode);

        var bigEndian = new byte[5];
        bigEndian[0] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(bigEndian.AsSpan(1), typeCode);

        var expected = ParseDimensions(dimensions);
        GeometryColumnDimension.ReadOrdinateMask(littleEndian).Should().Be(expected);
        GeometryColumnDimension.ReadOrdinateMask(bigEndian).Should().Be(expected);
    }

    [UnitTheory]
    [InlineData("ST_Force2D", "XYZM", "Z and M")]
    [InlineData("ST_Force2D", "XYZ", "Z values")]
    [InlineData("ST_Force2D", "XYM", "M values")]
    [InlineData("ST_Force3DM", "XYZM", "Z values")]
    [InlineData("ST_Force3DZ", "XYZM", "M values")]
    public void DroppedDimensionsWarning_WhenOrdinateIsDropped_NamesDroppedOrdinate(
        string forceFunction, string dimensions, string expectedText)
    {
        GeometryColumnDimension.DroppedDimensionsWarning(forceFunction, ParseDimensions(dimensions))
            .Should().NotBeNull()
            .And.Contain(expectedText);
    }

    [UnitTheory]
    [InlineData(null, "XYZM")]
    [InlineData("ST_Force4D", "XYZM")]
    [InlineData("ST_Force2D", "XY")]
    [InlineData("ST_Force3DZ", "XYZ")]
    [InlineData("ST_Force3DM", "XYM")]
    public void DroppedDimensionsWarning_WhenNothingIsDropped_ReturnsNull(
        string? forceFunction, string dimensions)
    {
        GeometryColumnDimension.DroppedDimensionsWarning(forceFunction, ParseDimensions(dimensions)).Should().BeNull();
    }

    private static (bool HasZ, bool HasM) ParseDimensions(string dimensions)
        => (dimensions.Contains('Z', StringComparison.Ordinal), dimensions.Contains('M', StringComparison.Ordinal));
}

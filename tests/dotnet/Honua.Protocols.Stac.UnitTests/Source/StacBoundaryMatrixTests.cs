// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Stac;
using Honua.Protocols.Stac.Services;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Stac;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class StacBoundaryMatrixTests
{
    [UnitTheory]
    [InlineData("offset:0", 0)]
    [InlineData("offset:10", 10)]
    [InlineData("offset:2147483647", int.MaxValue)]
    public void ContinuationToken_AcceptsValidNonNegativeOffsets(string token, int expectedOffset)
    {
        Assert.True(StacContinuationTokens.TryParse(token, out var offset));
        Assert.Equal(expectedOffset, offset);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("portal-token")]
    [InlineData("OFFSET:10")]
    [InlineData("offset:")]
    [InlineData("offset:-1")]
    [InlineData("offset:2147483648")]
    [InlineData("offset:10;DROP TABLE items")]
    [InlineData("offset:abc")]
    [InlineData("offset:1.5")]
    public void ContinuationToken_RejectsTamperedOrInvalidCursors(string? token)
    {
        Assert.False(StacContinuationTokens.IsCursor(token));
        Assert.False(StacContinuationTokens.TryParse(token, out _));
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData("1,2,3")]
    [InlineData("1,2,3,4,5")]
    [InlineData("1,2,abc,4")]
    [InlineData("1,2,NaN,4")]
    [InlineData("1,2,Infinity,4")]
    [InlineData("0,50,10,40")]
    [InlineData("-200,0,10,10")]
    [InlineData("0,-95,10,10")]
    [InlineData("0,0,2,10,10,1")]
    public void ParseBbox_RejectsMalformedOutOfRangeAndInvertedExtents(string bbox)
    {
        Assert.Null(StacFilterHelpers.ParseBbox(bbox));
    }

    [UnitTest]
    public void ParseBbox_ValidExtent_ReturnsSpatialFilter()
    {
        Assert.NotNull(StacFilterHelpers.ParseBbox("-122.5,37.7,-122.3,37.8"));
    }
}

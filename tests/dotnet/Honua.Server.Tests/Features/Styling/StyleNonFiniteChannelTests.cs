// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.StaticMap;
using Honua.Server.Features.Styling;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Tier", "Fast")]
public sealed class StyleNonFiniteChannelTests
{
    [UnitTheory]
    [InlineData("rgb(NaN, 0, 0)")]
    [InlineData("rgb(Infinity 0 0)")]
    [InlineData("rgb(-Infinity%, 0%, 0%)")]
    [InlineData("rgba(0, 0, 0, NaN)")]
    [InlineData("rgb(0 0 0 / Infinity)")]
    [InlineData("hsl(0, NaN%, 50%)")]
    [InlineData("hsl(0 100% Infinity%)")]
    public void TryParseMapLibreColor_NonFiniteChannel_IsRejected(string text)
    {
        StyleJsonUtilities.TryParseMapLibreColor(text, out _).Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("rgb(0.5, 0.5, 0.5)", new byte[] { 1, 1, 1, 255 })]
    [InlineData("rgb(1.0, 0.0, 0.5)", new byte[] { 1, 0, 1, 255 })]
    [InlineData("rgb(0.4, 0.6, 1.0)", new byte[] { 0, 1, 1, 255 })]
    [InlineData("rgb(0.5 1.0 0.0 / 0.5)", new byte[] { 1, 1, 0, 127 })]
    public void TryParseMapLibreColor_FractionalRgbChannelsAtOrBelowOne_UseByteScale(string text, byte[] expectedRgba)
    {
        StyleJsonUtilities.TryParseMapLibreColor(text, out var color).Should().BeTrue();
        color.Should().Be(new StyleColor(expectedRgba[0], expectedRgba[1], expectedRgba[2], expectedRgba[3]));
    }

    [UnitTest]
    public void ClampOpacity_NaN_LeavesTheColorOpaque()
    {
        StyleJsonUtilities.ClampOpacity(double.NaN).Should().Be(1d);
        StyleJsonUtilities.ClampOpacity(-0.5).Should().Be(0d);
        StyleJsonUtilities.ClampOpacity(2).Should().Be(1d);
    }

    [UnitTheory]
    [InlineData("1e30")]
    [InlineData("100.5")]
    public void TryParsePath_StrokeWidthAboveTheCap_IsRejected(string width)
    {
        StaticMapEndpoints.TryParsePath($"#FF0000:{width}|0,0|1,1", 10, out _, out var error).Should().BeFalse();
        error.Should().Be("Invalid path stroke width.");
    }

    [UnitTest]
    public void TryParsePath_StrokeWidthAtTheCap_IsAccepted()
    {
        StaticMapEndpoints.TryParsePath("#FF0000:100|0,0|1,1", 10, out var path, out _).Should().BeTrue();
        path.Should().NotBeNull();
    }
}

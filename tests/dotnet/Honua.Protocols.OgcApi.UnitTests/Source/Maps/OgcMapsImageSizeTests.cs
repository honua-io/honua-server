// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Api.Maps.Handlers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Maps;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class OgcMapsImageSizeTests
{
    private static readonly SkiaMapRenderer.RenderExtent TwoByOne = new(0, 0, 2, 1);

    [Fact]
    public void ResolveImageSize_WithOnlyWidth_DerivesHeightFromBboxAspect()
        => OgcMapsRenderingHandler.ResolveImageSize(512, null, TwoByOne).Should().Be((512, 256));

    [Fact]
    public void ResolveImageSize_WithOnlyHeight_DerivesWidthFromBboxAspect()
        => OgcMapsRenderingHandler.ResolveImageSize(null, 100, TwoByOne).Should().Be((200, 100));

    [Fact]
    public void ResolveImageSize_WithNeither_FitsTheLongerSideToTheDefault()
        => OgcMapsRenderingHandler.ResolveImageSize(null, null, new(0, 0, 1, 4)).Should().Be((64, 256));

    [Fact]
    public void ResolveImageSize_WithBoth_KeepsTheRequestedSize()
        => OgcMapsRenderingHandler.ResolveImageSize(300, 300, TwoByOne).Should().Be((300, 300));

    [Fact]
    public void ResolveImageSize_WithExtremeAspect_ClampsTheDerivedSideToTheMaximum()
        => OgcMapsRenderingHandler.ResolveImageSize(null, 256, new(0, 0, 1000, 1)).Should().Be((4096, 256));

    [Fact]
    public void ResolveImageSize_AcrossTheAntimeridian_UsesTheWrappedWidth()
    {
        var extent = OgcMapsRenderingHandler.ToOutputExtent([170, -5, -170, 5], 4326, 4326);

        OgcMapsRenderingHandler.ResolveImageSize(null, null, extent).Should().Be((256, 128));
    }

    [Fact]
    public void ToOutputExtent_ToWebMercator_StretchesHighLatitudesLikeTheRenderedMap()
    {
        var extent = OgcMapsRenderingHandler.ToOutputExtent([0, 60, 10, 70], 4326, 3857);

        var (width, height) = OgcMapsRenderingHandler.ResolveImageSize(null, null, extent);

        height.Should().Be(256);
        width.Should().BeLessThan(256 * 10 / 20, "ten degrees of longitude span far less than the Mercator height of 60-70N");
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.Ogc.Api.Maps.Handlers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Maps;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class OgcMapsImageSizeTests
{
    private static readonly double[] TwoByOneBbox = [0, 0, 2, 1];

    [Fact]
    public void ResolveImageSize_WithOnlyWidth_DerivesHeightFromBboxAspect()
        => OgcMapsRenderingHandler.ResolveImageSize(512, null, TwoByOneBbox).Should().Be((512, 256));

    [Fact]
    public void ResolveImageSize_WithOnlyHeight_DerivesWidthFromBboxAspect()
        => OgcMapsRenderingHandler.ResolveImageSize(null, 100, TwoByOneBbox).Should().Be((200, 100));

    [Fact]
    public void ResolveImageSize_WithNeither_FitsTheLongerSideToTheDefault()
        => OgcMapsRenderingHandler.ResolveImageSize(null, null, [0, 0, 1, 4]).Should().Be((64, 256));

    [Fact]
    public void ResolveImageSize_WithBoth_KeepsTheRequestedSize()
        => OgcMapsRenderingHandler.ResolveImageSize(300, 300, TwoByOneBbox).Should().Be((300, 300));

    [Fact]
    public void ResolveImageSize_WithExtremeAspect_ClampsTheDerivedSideToTheMaximum()
        => OgcMapsRenderingHandler.ResolveImageSize(null, 256, [0, 0, 1000, 1]).Should().Be((4096, 256));
}

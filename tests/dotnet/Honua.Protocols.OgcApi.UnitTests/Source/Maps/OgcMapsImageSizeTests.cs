// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Api.Maps.Handlers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Maps;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class OgcMapsImageSizeTests
{
    private static readonly SkiaMapRenderer.RenderExtent TwoByOne = new(0, 0, 2, 1);

    [Fact]
    public void ResolveImageSize_WithOnlyWidth_DerivesHeightFromBboxAspect()
        => OgcMapsImageSize.Resolve(512, null, TwoByOne).Should().Be((512, 256));

    [Fact]
    public void ResolveImageSize_WithOnlyHeight_DerivesWidthFromBboxAspect()
        => OgcMapsImageSize.Resolve(null, 100, TwoByOne).Should().Be((200, 100));

    [Fact]
    public void ResolveImageSize_WithNeither_FitsTheLongerSideToTheDefault()
        => OgcMapsImageSize.Resolve(null, null, new(0, 0, 1, 4)).Should().Be((64, 256));

    [Fact]
    public void ResolveImageSize_WithBoth_KeepsTheRequestedSize()
        => OgcMapsImageSize.Resolve(300, 300, TwoByOne).Should().Be((300, 300));

    [Fact]
    public void ResolveImageSize_WithExtremeAspect_ClampsTheDerivedSideToTheMaximum()
        => OgcMapsImageSize.Resolve(null, 256, new(0, 0, 1000, 1)).Should().Be((4096, 256));

    [Fact]
    public async Task NormalizeBoundingBoxForOutputCrsAsync_AcrossTheAntimeridian_UsesTheWrappedWidth()
    {
        var request = new MapRenderRequest
        {
            BoundingBox = [170, -5, -170, 5],
            BoundingBoxCrs = 4326,
            Crs = 4326,
            Width = 0,
            Height = 0
        };

        var (normalized, error) = await OgcMapsRenderingHandler.NormalizeBoundingBoxForOutputCrsAsync(
            request, context: null, CancellationToken.None);

        error.Should().BeNull();
        normalized.Should().NotBeNull();
        (normalized!.Value.Width, normalized.Value.Height).Should().Be((256, 128));
    }

    [Fact]
    public async Task NormalizeBoundingBoxForOutputCrsAsync_ToWebMercator_StretchesHighLatitudesLikeTheRenderedMap()
    {
        var request = new MapRenderRequest
        {
            BoundingBox = [0, 60, 10, 70],
            BoundingBoxCrs = 4326,
            Crs = 3857,
            Width = 0,
            Height = 0
        };

        var (normalized, error) = await OgcMapsRenderingHandler.NormalizeBoundingBoxForOutputCrsAsync(
            request, context: null, CancellationToken.None);

        error.Should().BeNull();
        normalized.Should().NotBeNull();
        normalized!.Value.Height.Should().Be(256);
        normalized.Value.Width.Should().BeLessThan(256 * 10 / 20, "ten degrees of longitude span far less than the Mercator height of 60-70N");
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute mock setup returns ValueTask.")]
    public async Task NormalizeBoundingBoxForOutputCrsAsync_WithProjectedOutputCrs_DerivesDimensionsFromTransformedExtent()
    {
        var transformService = Substitute.For<ICoordinateTransformService>();
        transformService.TransformExtentAsync(170, -45, 175, -40, 4326, 2193, Arg.Any<CancellationToken>())
            .Returns(((double MinX, double MinY, double MaxX, double MaxY)?)(1_000_000, 5_000_000, 1_100_000, 5_200_000));
        var services = new ServiceCollection()
            .AddSingleton(transformService)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var request = new MapRenderRequest
        {
            BoundingBox = [170, -45, 175, -40],
            BoundingBoxCrs = 4326,
            Crs = 2193,
            Width = 200,
            Height = 0
        };

        var (normalized, error) = await OgcMapsRenderingHandler.NormalizeBoundingBoxForOutputCrsAsync(
            request, context, CancellationToken.None);

        error.Should().BeNull();
        normalized.Should().NotBeNull();
        (normalized!.Value.Width, normalized.Value.Height).Should().Be((200, 400));
    }
}

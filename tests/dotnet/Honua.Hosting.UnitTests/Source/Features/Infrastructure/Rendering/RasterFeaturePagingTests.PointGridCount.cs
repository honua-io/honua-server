// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

public partial class RasterFeaturePagingTests
{
    [UnitTest]
    public async Task DrawAllLayerFeaturesAsync_GriddedPointCells_ReportsSummedFeatureCount()
    {
        var reader = Substitute.For<IFeatureReader, IRasterPointReader>();
        ((IRasterPointReader)reader)
            .QueryProjectedPointsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.ArgAt<FeatureQuery>(1);
                query.RasterPointGrid.Should().NotBeNull();
                return query.Offset switch
                {
                    null or 0 => ImmutableArray.Create(
                        new ProjectedPoint(20, 40, FeatureCount: 350),
                        new ProjectedPoint(60, 40, FeatureCount: 650)),
                    _ => ImmutableArray<ProjectedPoint>.Empty
                };
            });

        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        var draw = CreatePointDraw(reader, canvas, RedCircleStyle) with
        {
            Query = new FeatureQuery { Limit = 2, ExcludeAttributes = true }
        };

        var count = await RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(draw, CancellationToken.None);

        count.Should().Be(1000, "the rendered feature count must sum per-cell feature counts rather than occupied cells");
        await ((IRasterPointReader)reader).Received(1).QueryProjectedPointsAsync(
            LayerId,
            Arg.Is<FeatureQuery>(q => q.Offset == 2 && q.Limit == 2),
            Arg.Any<CancellationToken>());
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

public sealed class RasterPointReadAheadTests
{
    private const int Layer = 17;
    private const int PageSize = 1024;
    private const int CanvasBytes = 100 * 100 * 4;
    private const int ProbeWidth = 256;
    private const int ProbeHeight = 192;
    private const int SpareBytes = ProbeWidth * ProbeHeight * 4;
    private static readonly ImmutableArray<ProjectedPoint> Full = Enumerable.Range(0, PageSize)
        .Select(i => new ProjectedPoint(2 + i % 90, 5 + i / 90)).ToImmutableArray();

    [UnitTest]
    public async Task DrawAllLayerFeaturesAsync_RecordedPointPage_SeparatesProjectionFromDrawing()
    {
        using var span = new Activity("map")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
            IsAllDataRequested = true
        };
        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        var reader = Reader((_, _) => Task.FromResult(ImmutableArray.Create(new ProjectedPoint(20, 80))));
        var draw = CreateDraw(reader, canvas, null) with
        {
            Trace = new RasterRenderTrace(span),
            Transform = (x, y) =>
            {
                span.GetTagItem(RasterRenderTrace.Read).Should().BeOfType<double>();
                span.GetTagItem("honua.render.prepare_ms").Should().BeNull();
                span.GetTagItem(RasterRenderTrace.Draw).Should().BeNull();
                return new SKPoint((float)x, 100 - (float)y);
            }
        };

        var count = await RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(draw, CancellationToken.None);

        count.Should().Be(1);
        span.GetTagItem("honua.render.prepare_ms").Should().BeOfType<double>();
        span.GetTagItem(RasterRenderTrace.Draw).Should().BeOfType<double>();
        span.TagObjects.Should().HaveCount(3);
    }

    [UnitTest]
    public async Task DrawAllLayerFeaturesAsync_FullPages_StartsOneReadAheadAndDrawsInOrder()
    {
        using var limiter = new RasterRenderCapacityLimiter(2, CanvasBytes + SpareBytes, TimeSpan.Zero);
        using var lease = await limiter.TryAcquireAsync(100, 100, CancellationToken.None);
        using var actual = new SKBitmap(100, 100);
        using var expected = new SKBitmap(100, 100);
        var ahead = await DrawPagesAsync(actual, lease);
        var serial = await DrawPagesAsync(expected, null);

        ahead.Should().Equal("read 0", "read 1024", "paint 0", "read 2048", "paint 1024", "paint 2048");
        serial.Should().Equal("read 0", "paint 0", "read 1024", "paint 1024", "read 2048", "paint 2048");
        actual.Bytes.Should().Equal(expected.Bytes);
        actual.GetPixel(95, 5).Alpha.Should().BePositive();
        await AssertSpareCapacityAsync(limiter);
    }

    private static async Task<List<string>> DrawPagesAsync(SKBitmap bitmap, RasterRenderCapacityLimiter.Lease? lease)
    {
        var log = new List<string>();
        var painted = 0;
        var reader = Reader((offset, _) =>
        {
            log.Add($"read {offset}");
            return Task.FromResult(offset switch
            {
                0 or PageSize => Full,
                PageSize * 2 => ImmutableArray.Create(new ProjectedPoint(95, 95)),
                _ => throw new InvalidOperationException("Read past the last page")
            });
        });
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        var draw = CreateDraw(reader, canvas, lease) with
        {
            Transform = (x, y) =>
            {
                if (painted % PageSize == 0)
                {
                    log.Add($"paint {painted}");
                }
                painted++;
                return new SKPoint((float)x, 100 - (float)y);
            }
        };
        var count = await RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(draw, CancellationToken.None);
        count.Should().Be(2 * PageSize + 1);
        return log;
    }

    [UnitTest]
    public async Task DrawAllLayerFeaturesAsync_PendingPage_OverlapsPaintAndAdvancesFromRequestedOffset()
    {
        const int initial = 73;
        using var limiter = new RasterRenderCapacityLimiter(1, CanvasBytes + SpareBytes, TimeSpan.Zero);
        using var lease = await limiter.TryAcquireAsync(100, 100, CancellationToken.None);
        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        var painted = 0;
        var firstPainted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new List<(int Offset, int Painted)>();
        var reader = Reader(async (offset, token) =>
        {
            reads.Add((offset, painted));
            if (offset == initial + PageSize)
            {
                await firstPainted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            }

            return ReadTwoPages(offset - initial);
        });
        var draw = CreateDraw(reader, canvas, lease);
        var count = await RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(draw with
        {
            Query = draw.Query with { Offset = initial },
            Transform = (x, y) =>
            {
                if (++painted == PageSize)
                {
                    firstPainted.SetResult();
                }
                return new SKPoint((float)x, (float)y);
            }
        }, CancellationToken.None);

        reads.Should().Equal((initial, 0), (initial + PageSize, 0), (initial + 2 * PageSize, PageSize));
        painted.Should().Be(2 * PageSize);
        count.Should().Be(painted);
    }

    [UnitTest]
    public async Task TryReservePointPage_MaximumCanvas_PreservesCapacityForOtherRenderers()
    {
        // Dimensions alone reserve admission. No image buffers are allocated.
        using var limiter = new RasterRenderCapacityLimiter(2, 2L * 4096 * 4096 * 4, TimeSpan.Zero);
        using var current = await limiter.TryAcquireAsync(4096, 4096, CancellationToken.None);
        using var page = current!.TryReservePointPage(PageSize);

        using var peer = await limiter.TryAcquireAsync(4096, 4096, CancellationToken.None);

        peer.Should().NotBeNull();
        page.Should().BeNull();
    }

    [UnitTest]
    public async Task DrawAllLayerFeaturesAsync_NoBufferCapacity_KeepsSequentialPageOrder()
    {
        using var limiter = new RasterRenderCapacityLimiter(1, CanvasBytes, TimeSpan.Zero);
        using var lease = await limiter.TryAcquireAsync(100, 100, CancellationToken.None);
        using var bitmap = new SKBitmap(100, 100);

        var order = await DrawPagesAsync(bitmap, lease);

        order.Should().Equal("read 0", "paint 0", "read 1024", "paint 1024", "read 2048", "paint 2048");
    }

    [UnitTest]
    public async Task DrawAllLayerFeaturesAsync_DrawThrows_CancelsAndObservesPendingPageBeforeReturning()
    {
        using var limiter = new RasterRenderCapacityLimiter(2, CanvasBytes + SpareBytes, TimeSpan.Zero);
        using var lease = await limiter.TryAcquireAsync(100, 100, CancellationToken.None);
        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        var drained = false;
        var reader = Reader(async (offset, token) =>
        {
            if (offset == 0)
            {
                return Full;
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), token);
                return Full;
            }
            catch (OperationCanceledException)
            {
                drained = true;
                throw new IOException("Read failed during cancellation");
            }
        });
        var draw = CreateDraw(reader, canvas, lease) with
        {
            Transform = static (_, _) => throw new InvalidOperationException("Paint failed")
        };

        var act = () => RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(draw, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Paint failed");
        drained.Should().BeTrue();
        await AssertSpareCapacityAsync(limiter);
    }

    [UnitTest]
    public async Task DrawAllLayerFeaturesAsync_FollowingReadFails_PropagatesErrorAndReleasesMemory()
    {
        using var limiter = new RasterRenderCapacityLimiter(2, CanvasBytes + SpareBytes, TimeSpan.Zero);
        using var lease = await limiter.TryAcquireAsync(100, 100, CancellationToken.None);
        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        var reader = Reader((offset, _) => offset == 0 ? Task.FromResult(Full)
            : Task.FromException<ImmutableArray<ProjectedPoint>>(new IOException("Read failed")));
        var draw = CreateDraw(reader, canvas, lease);
        var act = () => RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(draw, CancellationToken.None);

        await act.Should().ThrowAsync<IOException>().WithMessage("Read failed");
        await AssertSpareCapacityAsync(limiter);
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(PageSize)]
    public async Task DrawAllLayerFeaturesAsync_FinalPage_StopsAfterFirstShortRead(int returned)
    {
        using var limiter = new RasterRenderCapacityLimiter(2, CanvasBytes + SpareBytes, TimeSpan.Zero);
        using var lease = await limiter.TryAcquireAsync(100, 100, CancellationToken.None);
        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        var offsets = new List<int>();
        var reader = Reader((offset, _) =>
        {
            offsets.Add(offset);
            return Task.FromResult(offset == 0 ? Full[..returned] : ImmutableArray<ProjectedPoint>.Empty);
        });

        var count = await RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(CreateDraw(reader, canvas, lease), CancellationToken.None);

        count.Should().Be(returned);
        offsets.Should().Equal(returned == PageSize ? new[] { 0, PageSize } : new[] { 0 });
    }

    [UnitTest]
    public async Task DrawAllLayerFeaturesAsync_ImplicitOrder_SkipsReadAhead()
    {
        using var limiter = new RasterRenderCapacityLimiter(1, CanvasBytes + SpareBytes, TimeSpan.Zero);
        using var lease = await limiter.TryAcquireAsync(100, 100, CancellationToken.None);
        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        var painted = 0;
        var reader = Reader((offset, _) =>
        {
            painted.Should().Be(offset);
            return Task.FromResult(offset == 0 ? Full : ImmutableArray<ProjectedPoint>.Empty);
        });

        var draw = CreateDraw(reader, canvas, lease);
        var count = await RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(draw with
        {
            Query = draw.Query with { OrderBy = null },
            Transform = (x, y) =>
            {
                painted++;
                return new SKPoint((float)x, (float)y);
            }
        }, CancellationToken.None);

        count.Should().Be(PageSize);
        painted.Should().Be(count);
    }

    [UnitTest]
    public async Task DrawAllLayerFeaturesAsync_UninitializedFirstPage_IsEmpty()
    {
        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        var reader = Reader((_, _) => Task.FromResult(default(ImmutableArray<ProjectedPoint>)));

        var count = await RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(CreateDraw(reader, canvas, null), CancellationToken.None);

        count.Should().Be(0);
    }

    [UnitTest]
    public async Task DrawAllLayerFeaturesAsync_DisconnectBeforeEmptyPageArrives_ObservesCancellation()
    {
        using var limiter = new RasterRenderCapacityLimiter(2, CanvasBytes + SpareBytes, TimeSpan.Zero);
        using var lease = await limiter.TryAcquireAsync(100, 100, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        var last = new TaskCompletionSource<ImmutableArray<ProjectedPoint>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Reader((offset, _) => offset == 0 ? Task.FromResult(Full) : last.Task);
        var render = RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(CreateDraw(reader, canvas, lease), cancellation.Token);

        cancellation.Cancel();
        last.SetResult(ImmutableArray<ProjectedPoint>.Empty);

        Func<Task> act = () => render;
        await act.Should().ThrowAsync<OperationCanceledException>();
        await AssertSpareCapacityAsync(limiter);
    }

    [UnitTest]
    public async Task DrawAllLayerFeaturesAsync_DisconnectDuringPaint_DrainsReadAndReturnsCapacity()
    {
        using var limiter = new RasterRenderCapacityLimiter(2, CanvasBytes + SpareBytes, TimeSpan.Zero);
        using var cancellation = new CancellationTokenSource();
        using var lease = await limiter.TryAcquireAsync(100, 100, cancellation.Token);
        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        var drained = false;
        var memoryReserved = false;
        var reader = Reader(async (offset, token) =>
        {
            if (offset == 0)
            {
                return Full;
            }
            try
            {
                return await WaitForCancellationAsync(limiter, reserved => memoryReserved = reserved, token);
            }
            finally
            {
                drained = true;
            }
        });
        var draw = CreateDraw(reader, canvas, lease) with
        {
            Transform = (x, y) =>
            {
                cancellation.Cancel();
                return new SKPoint((float)x, (float)y);
            }
        };
        var act = () => RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(draw, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        drained.Should().BeTrue();
        memoryReserved.Should().BeTrue();
        await AssertSpareCapacityAsync(limiter);
    }

    private static ImmutableArray<ProjectedPoint> ReadTwoPages(int offset) => offset switch
    {
        0 or PageSize => Full,
        2 * PageSize => ImmutableArray<ProjectedPoint>.Empty,
        _ => throw new InvalidOperationException("Unexpected read offset")
    };

    private static async Task<ImmutableArray<ProjectedPoint>> WaitForCancellationAsync(
        RasterRenderCapacityLimiter limiter, Action<bool> recordReservation, CancellationToken token)
    {
        using var probe = await limiter.TryAcquireAsync(ProbeWidth, ProbeHeight, token);
        recordReservation(probe is null);
        await Task.Delay(TimeSpan.FromSeconds(3), token);
        return Full;
    }

    private static async Task AssertSpareCapacityAsync(RasterRenderCapacityLimiter limiter)
    {
        using var probe = await limiter.TryAcquireAsync(ProbeWidth, ProbeHeight, CancellationToken.None);
        probe.Should().NotBeNull();
    }

    private static IFeatureReader Reader(Func<int, CancellationToken, Task<ImmutableArray<ProjectedPoint>>> read)
    {
        var reader = Substitute.For<IFeatureReader, IRasterPointReader>();
        ((IRasterPointReader)reader).QueryProjectedPointsAsync(Layer, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => read(call.Arg<FeatureQuery>().Offset ?? 0, call.Arg<CancellationToken>()));
        return reader;
    }

    private static RasterLayerDraw CreateDraw(IFeatureReader reader, SKCanvas canvas, RasterRenderCapacityLimiter.Lease? lease)
        => new()
        {
            Reader = reader,
            LayerId = Layer,
            Canvas = canvas,
            RenderLease = lease,
            GeometryType = MetadataV2GeometryType.Point,
            StylePlan = RasterMapRenderingPipeline.BuildRasterStylePlanFromJson(
                """[{"id":"points","type":"circle","paint":{"circle-radius":2,"circle-color":"#f00"}}]"""),
            Query = new FeatureQuery { Limit = PageSize, ExcludeAttributes = true, OrderBy = [new OrderByClause("objectid")] },
            Extent = new SkiaMapRenderer.RenderExtent(0, 0, 100, 100),
            ImageWidth = 100,
            ImageHeight = 100,
            Zoom = RenderZoom.At(10),
            Transform = static (x, y) => new SKPoint((float)x, 100 - (float)y)
        };
}

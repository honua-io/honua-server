// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Infrastructure.Rendering;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.Query)]
public sealed class RasterTileAdmissionTests
{
    private const int TileSize = RasterMapRenderingPipeline.TileSize;
    private const int TileBytes = TileSize * TileSize * 4;
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    [UnitTest]
    public async Task RenderRasterTileForExportAsync_FourActiveRendersAndSixWaiters_AllWaitersCanRender()
    {
        using var gate = CreateGate(new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 8 });
        using var limiter = new RasterRenderCapacityLimiter(4, TileBytes * 4, WaitTimeout);
        using var services = CreateServices(gate, limiter);
        var held = new Stack<IDisposable>();
        Task<byte[]>[] pending;
        try
        {
            for (var i = 0; i < 4; i++)
            {
                held.Push((await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None))!);
                held.Push(await gate.TryAcquireAsync("tile.render"));
            }

            pending = Enumerable.Range(0, 6).Select(_ => RenderAsync(services)).ToArray();
            gate.ActiveOperations.Should().Be(4);
            gate.WaitingOperations.Should().Be(6);
        }
        finally
        {
            foreach (var lease in held)
            {
                lease.Dispose();
            }
        }

        var tiles = await Task.WhenAll(pending);
        tiles.Should().OnlyContain(tile => tile.Length > 0);
        gate.WaitingOperations.Should().Be(0);
        gate.ActiveOperations.Should().Be(0);
    }

    [UnitTest]
    public async Task RenderRasterTileForExportAsync_RendererBusy_ReservesSharedWaitPositionInsteadOfHeavySlot()
    {
        using var gate = CreateGate(new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1 });
        using var limiter = new RasterRenderCapacityLimiter(1, TileBytes, WaitTimeout);
        using var services = CreateServices(gate, limiter);
        using var held = await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None);

        var pending = RenderAsync(services);
        gate.WaitingOperations.Should().Be(1);
        gate.ActiveOperations.Should().Be(0);
        using (var other = await gate.TryAcquireAsync("mapserver.export"))
        {
            other.IsAdmitted.Should().BeTrue();
            var wait = new HeavyWorkOperation("wms.getmap", DefaultAcquireTimeoutMs: 5_000);
            var overflow = gate.TryAcquireAsync(wait).AsTask();
            overflow.IsCompletedSuccessfully.Should().BeTrue();
            using var shed = await overflow;
            shed.ShedReason.Should().Be(HeavyWorkShedReason.ConcurrencyLimit);
        }

        held!.Dispose();
        (await pending).Should().NotBeEmpty();
        gate.WaitingOperations.Should().Be(0);
        gate.ActiveOperations.Should().Be(0);
    }

    [UnitTest]
    public async Task RenderRasterTileForExportAsync_QueueFullAndCancellation_RetainsRetryDelayAndReleasesPosition()
    {
        using var gate = CreateGate(new HeavyWorkAdmissionOptions
        {
            MaxConcurrentOperations = 2,
            MaxQueuedOperations = 1,
            RetryAfterSeconds = 7
        });
        using var limiter = new RasterRenderCapacityLimiter(1, TileBytes, WaitTimeout);
        using var services = CreateServices(gate, limiter);
        using var held = await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        var pending = RenderAsync(services, cancellation.Token);
        await AssertShedImmediatelyAsync(RenderAsync(services), 7);
        gate.WaitingOperations.Should().Be(1);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        gate.WaitingOperations.Should().Be(0);
        gate.ActiveOperations.Should().Be(0);

        var replacement = RenderAsync(services);
        gate.WaitingOperations.Should().Be(1);
        held!.Dispose();
        (await replacement).Should().NotBeEmpty();
    }

    [UnitTest]
    public async Task RenderRasterTileForExportAsync_MemoryPressureBeforeAndDuringWait_ShedsAndReleasesRenderer()
    {
        var probe = new FakeMemoryPressureProbe(900, 1000);
        using var gate = new HeavyWorkAdmissionGate(new HeavyWorkAdmissionOptions
        {
            MaxConcurrentOperations = 1,
            MemoryPressureRetryAfterSeconds = 9
        }, probe);
        using var limiter = new RasterRenderCapacityLimiter(1, TileBytes, WaitTimeout);
        using var services = CreateServices(gate, limiter);
        using var held = await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None);

        await AssertShedImmediatelyAsync(RenderAsync(services), 9);
        gate.WaitingOperations.Should().Be(0);
        probe.SetLoadRatio(0.5);
        var pending = RenderAsync(services);
        gate.WaitingOperations.Should().Be(1);
        probe.SetLoadRatio(0.9);
        held!.Dispose();
        var error = await Assert.ThrowsAsync<RasterRenderCapacityExceededException>(() => pending);
        error.RetryAfterSeconds.Should().Be(9);
        gate.ActiveOperations.Should().Be(0);
        gate.WaitingOperations.Should().Be(0);
        probe.SetLoadRatio(0.5);
        (await RenderAsync(services)).Should().NotBeEmpty();
    }

    [UnitTest]
    public async Task RenderRasterTileForExportAsync_HeavySlotTakenBeforeAndDuringWait_FailsFastAtBothChecks()
    {
        using var gate = CreateGate(new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1, AcquireTimeoutMs = 0 });
        using var limiter = new RasterRenderCapacityLimiter(1, TileBytes, WaitTimeout);
        using var services = CreateServices(gate, limiter);
        using var held = await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None);
        using (var busy = await gate.TryAcquireAsync("wms.getmap"))
        {
            await AssertShedImmediatelyAsync(RenderAsync(services), HeavyWorkAdmissionOptions.DefaultRetryAfterSeconds);
            gate.WaitingOperations.Should().Be(0);
        }

        var pending = RenderAsync(services);
        using var other = await gate.TryAcquireAsync("wms.getmap");
        other.IsAdmitted.Should().BeTrue();
        held!.Dispose();
        var error = await Assert.ThrowsAsync<RasterRenderCapacityExceededException>(() => pending);
        error.RetryAfterSeconds.Should().Be(HeavyWorkAdmissionOptions.DefaultRetryAfterSeconds);
        gate.WaitingOperations.Should().Be(0);
        gate.ActiveOperations.Should().Be(1);
        using var recovered = await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None);
        recovered.Should().NotBeNull();
    }

    [UnitTest]
    public async Task RenderRasterTileForExportAsync_TimeoutIncreasedDuringRendererWait_StillAcquiresHeavySlotImmediately()
    {
        var options = new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1 };
        using var gate = CreateGate(options);
        using var limiter = new RasterRenderCapacityLimiter(1, TileBytes, WaitTimeout);
        using var services = CreateServices(gate, limiter);
        using var held = await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None);
        var pending = RenderAsync(services);
        gate.WaitingOperations.Should().Be(1);

        options.AcquireTimeoutMs = 30_000;
        using var other = await gate.TryAcquireAsync("wms.getmap");
        other.IsAdmitted.Should().BeTrue();
        held!.Dispose();
        var error = await Assert.ThrowsAsync<RasterRenderCapacityExceededException>(
            () => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        error.RetryAfterSeconds.Should().Be(HeavyWorkAdmissionOptions.DefaultRetryAfterSeconds);
        gate.WaitingOperations.Should().Be(0);
        gate.ActiveOperations.Should().Be(1);
    }

    [UnitTest]
    public async Task RenderRasterTileForExportAsync_PositiveHeavyTimeout_WaitsForHeavySlotWithoutHoldingRenderer()
    {
        using var gate = CreateGate(new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1, AcquireTimeoutMs = 30_000 });
        using var limiter = new RasterRenderCapacityLimiter(1, TileBytes, TimeSpan.Zero);
        using var services = CreateServices(gate, limiter);
        using var busy = await gate.TryAcquireAsync("wms.getmap");

        var pending = RenderAsync(services);
        gate.WaitingOperations.Should().Be(1);
        using var held = await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None);
        held.Should().NotBeNull();
        busy.Dispose();
        var error = await Assert.ThrowsAsync<RasterRenderCapacityExceededException>(() => pending);
        error.RetryAfterSeconds.Should().Be(RasterRenderCapacityLimiter.RetryAfterSeconds);
        gate.ActiveOperations.Should().Be(0);
        gate.WaitingOperations.Should().Be(0);
    }

    [UnitTest]
    public async Task RenderRasterTileForExportAsync_RenderWaitExpires_ReleasesPositionAndKeepsRendererRetryDelay()
    {
        using var gate = CreateGate(new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1 });
        using var limiter = new RasterRenderCapacityLimiter(1, TileBytes, TimeSpan.FromMilliseconds(10));
        using var services = CreateServices(gate, limiter);
        using var held = await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None);

        var error = await Assert.ThrowsAsync<RasterRenderCapacityExceededException>(() => RenderAsync(services));
        error.RetryAfterSeconds.Should().Be(RasterRenderCapacityLimiter.RetryAfterSeconds);
        gate.ActiveOperations.Should().Be(0);
        gate.WaitingOperations.Should().Be(0);
    }

    private static HeavyWorkAdmissionGate CreateGate(HeavyWorkAdmissionOptions options)
        => new(options, new FakeMemoryPressureProbe(500, 1000));

    private static ServiceProvider CreateServices(HeavyWorkAdmissionGate gate, RasterRenderCapacityLimiter limiter)
        => new ServiceCollection().AddSingleton(gate).AddSingleton(limiter).BuildServiceProvider();

    private static Task<byte[]> RenderAsync(IServiceProvider services, CancellationToken cancellationToken = default)
        => RasterMapRenderingPipeline.RenderRasterTileForExportAsync(
            services, serviceSrid: 4326, renderLayers: [], z: 0, y: 0, x: 0, maxFeatures: 100, cancellationToken: cancellationToken);

    private static async Task AssertShedImmediatelyAsync(Task request, int retryAfterSeconds)
    {
        request.IsCompleted.Should().BeTrue();
        var error = await Assert.ThrowsAsync<RasterRenderCapacityExceededException>(() => request);
        error.RetryAfterSeconds.Should().Be(retryAfterSeconds);
    }
}

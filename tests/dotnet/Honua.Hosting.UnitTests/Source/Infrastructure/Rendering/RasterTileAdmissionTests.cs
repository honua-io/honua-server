// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Rendering;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.Query)]
public sealed class RasterTileAdmissionTests
{
    private const int TileSize = RasterMapRenderingPipeline.TileSize;
    private const int TileBytes = TileSize * TileSize * 4;
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    [UnitTheory]
    [InlineData(0)]
    [InlineData(50)]
    public async Task TryAcquireCombinedRenderLeaseAsync_SampledExport_SeparatesRendererWaitAndAdmission(int timeout)
    {
        using var gate = CreateGate(new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1, AcquireTimeoutMs = timeout });
        var limiter = new RasterRenderCapacityLimiter(1, TileBytes, WaitTimeout);
        using var services = CreateServices(gate, limiter);
        using var span = new Activity("map").Start();
        span.ActivityTraceFlags = ActivityTraceFlags.Recorded;
        span.IsAllDataRequested = true;

        var (lease, error) = await AcquireExportAsync(services);
        using var acquired = lease;

        error.Should().BeNull();
        acquired.Should().NotBeNull();
        span.GetTagItem(RasterRenderTrace.Admission).Should().BeOfType<double>();
        span.GetTagItem(RasterRenderTrace.RendererWait).Should().BeOfType<double>();
    }

    [UnitTest]
    public async Task TryAcquireCombinedRenderLeaseAsync_TenExports_WaitForRendererWithoutUsingActiveSlots()
    {
        using var gate = CreateGate(new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 8, AcquireTimeoutMs = 0 });
        var limiter = new RasterRenderCapacityLimiter(4, TileBytes * 4, WaitTimeout);
        using var services = CreateServices(gate, limiter);
        var held = new Stack<IDisposable>();
        Task[] pending;
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var (lease, error) = await AcquireExportAsync(services);
                error.Should().BeNull();
                held.Push(lease!);
            }

            pending = Enumerable.Range(0, 6).Select(async _ =>
            {
                var (lease, error) = await AcquireExportAsync(services);
                using var acquired = lease;
                error.Should().BeNull();
                acquired.Should().NotBeNull();
            }).ToArray();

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

        await Task.WhenAll(pending);
        gate.WaitingOperations.Should().Be(0);
        gate.ActiveOperations.Should().Be(0);
    }

    [UnitTest]
    public async Task TryAcquireCombinedRenderLeaseAsync_FullQueueAndCancellation_ReleasePriorLeaseOnce()
    {
        using var gate = CreateGate(new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 2, MaxQueuedOperations = 1, AcquireTimeoutMs = 0 });
        var limiter = new RasterRenderCapacityLimiter(1, TileBytes, WaitTimeout);
        using var services = CreateServices(gate, limiter);
        using var held = await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        using var waiting = new CountingLease();
        using var rejected = new CountingLease();
        var pending = AcquireExportAsync(services, waiting, cancellation.Token).AsTask();
        gate.WaitingOperations.Should().Be(1);
        gate.ActiveOperations.Should().Be(0);

        var (lease, error) = await AcquireExportAsync(services, rejected);
        lease.Should().BeNull();
        error.Should().BeOfType<BackpressureHttpResult>();
        rejected.DisposeCount.Should().Be(1);
        waiting.DisposeCount.Should().Be(0);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        waiting.DisposeCount.Should().Be(1);
        gate.WaitingOperations.Should().Be(0);
        gate.ActiveOperations.Should().Be(0);

        held!.Dispose();
        using var prior = new CountingLease();
        var (acquired, retryError) = await AcquireExportAsync(services, prior);
        retryError.Should().BeNull();
        prior.DisposeCount.Should().Be(0);
        acquired!.Dispose();
        await acquired.DisposeAsync();
        prior.DisposeCount.Should().Be(1);
        gate.ActiveOperations.Should().Be(0);
    }

    [UnitTest]
    public async Task TryAcquireCombinedRenderLeaseAsync_GateResolutionFails_ReleasesPriorLeaseOnce()
    {
        using var services = new ServiceCollection()
            .AddSingleton<HeavyWorkAdmissionGate>(_ => throw new InvalidOperationException("Invalid gate options"))
            .BuildServiceProvider();
        using var prior = new CountingLease();

        await Assert.ThrowsAsync<InvalidOperationException>(() => AcquireExportAsync(services, prior).AsTask());

        prior.DisposeCount.Should().Be(1);
    }

    [UnitTest]
    public async Task Dispose_HeavyLeaseThrows_StillReleasesRendererAndPriorLeaseOnce()
    {
        var limiter = new RasterRenderCapacityLimiter(1, TileBytes, TimeSpan.Zero);
        using var prior = new CountingLease();
        var heavy = Substitute.For<IDisposable>();
        heavy.When(lease => lease.Dispose()).Do(_ => throw new InvalidOperationException());
        var render = await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None);
        render.Should().NotBeNull();
        using var scope = new RasterAdmissionLeaseScope(prior, render, heavy);

        Assert.Throws<InvalidOperationException>(scope.Dispose);
        scope.Dispose();

        heavy.Received(1).Dispose();
        prior.DisposeCount.Should().Be(1);
        using var next = await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None);
        next.Should().NotBeNull();
    }

    private static ValueTask<(RasterAdmissionLeaseScope? Lease, IResult? Error)> AcquireExportAsync(
        IServiceProvider services, IDisposable? prior = null, CancellationToken cancellationToken = default)
        => HeavyWorkAdmissionHttpResults.TryAcquireCombinedRenderLeaseAsync(
            new DefaultHttpContext { RequestServices = services },
            ("mapserver.export", TileSize, TileSize),
            (prior, cancellationToken));

    private sealed class CountingLease : IDisposable
    {
        internal int DisposeCount { get; private set; }

        public void Dispose() => DisposeCount++;
    }

    [UnitTest]
    public async Task RenderRasterTileForExportAsync_FourActiveRendersAndSixWaiters_AllWaitersCanRender()
    {
        using var gate = CreateGate(new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 8, AcquireTimeoutMs = 0 });
        var limiter = new RasterRenderCapacityLimiter(4, TileBytes * 4, WaitTimeout);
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

    [UnitTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RenderRasterTileForExportAsync_RendererBusy_CountsTowardGlobalAndCallerQueueLimits(int maxQueued)
    {
        using var caller = WorkCaller.Begin(WorkCaller.SignedIn("reader"));
        var options = new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1, MaxQueuedOperations = maxQueued, AcquireTimeoutMs = 0 };
        using var gate = CreateGate(options);
        var limiter = new RasterRenderCapacityLimiter(1, TileBytes, WaitTimeout);
        using var services = CreateServices(gate, limiter);
        using var held = await limiter.TryAcquireAsync(TileSize, TileSize, CancellationToken.None);

        var pending = RenderAsync(services);
        gate.WaitingOperations.Should().Be(1);
        gate.ActiveOperations.Should().Be(0);
        using (var other = await gate.TryAcquireAsync("mapserver.export"))
        {
            other.IsAdmitted.Should().BeTrue();
            options.AcquireTimeoutMs = 5_000;
            var overflow = gate.TryAcquireAsync("wms.getmap").AsTask();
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
            AcquireTimeoutMs = 0,
            RetryAfterSeconds = 7
        });
        var limiter = new RasterRenderCapacityLimiter(1, TileBytes, WaitTimeout);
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
            AcquireTimeoutMs = 0,
            MemoryPressureRetryAfterSeconds = 9
        }, probe);
        var limiter = new RasterRenderCapacityLimiter(1, TileBytes, WaitTimeout);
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
        var limiter = new RasterRenderCapacityLimiter(1, TileBytes, WaitTimeout);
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
        var options = new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1, AcquireTimeoutMs = 0 };
        using var gate = CreateGate(options);
        var limiter = new RasterRenderCapacityLimiter(1, TileBytes, WaitTimeout);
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

    [UnitTheory]
    [InlineData(null)]
    [InlineData(30_000)]
    public async Task RenderRasterTileForExportAsync_DefaultOrPositiveTimeout_WaitsForHeavySlotWithoutHoldingRenderer(int? timeout)
    {
        var options = new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1 };
        if (timeout.HasValue)
        {
            options.AcquireTimeoutMs = timeout.Value;
        }

        using var gate = CreateGate(options);
        var limiter = new RasterRenderCapacityLimiter(1, TileBytes, TimeSpan.Zero);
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
        using var gate = CreateGate(new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1, AcquireTimeoutMs = 0 });
        var limiter = new RasterRenderCapacityLimiter(1, TileBytes, TimeSpan.FromMilliseconds(10));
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

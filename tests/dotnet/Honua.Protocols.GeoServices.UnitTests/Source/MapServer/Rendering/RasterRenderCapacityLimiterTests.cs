// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer.Rendering;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class RasterRenderCapacityLimiterTests
{
    [Fact]
    public async Task TryAcquireAsync_LargeCanvasReleased_ServesEachWaitingCallerBeforeASecondRender()
    {
        var limiter = new RasterRenderCapacityLimiter(3, 1024, TimeSpan.FromSeconds(30));
        using var fullCanvas = await limiter.TryAcquireAsync(16, 16, CancellationToken.None);
        var first = QueueRender("one");
        var repeat = QueueRender("one");
        var second = QueueRender("two");
        var third = QueueRender("three");

        fullCanvas!.Dispose();

        using var firstLease = await first.WaitAsync(TimeSpan.FromSeconds(10));
        using var secondLease = await second.WaitAsync(TimeSpan.FromSeconds(10));
        firstLease.Should().NotBeNull();
        secondLease.Should().NotBeNull();
        var admitted = await Task.WhenAny(repeat, third).WaitAsync(TimeSpan.FromSeconds(10));
        admitted.Should().BeSameAs(third);
        using var thirdLease = await third;
        thirdLease.Should().NotBeNull();
        repeat.IsCompleted.Should().BeFalse();

        firstLease!.Dispose();
        using var repeatLease = await repeat.WaitAsync(TimeSpan.FromSeconds(10));
        repeatLease.Should().NotBeNull();

        Task<RasterRenderCapacityLimiter.Lease?> QueueRender(string caller)
        {
            using var scope = WorkCaller.Begin(WorkCaller.SignedIn(caller));
            return limiter.TryAcquireAsync(4, 4, CancellationToken.None).AsTask();
        }
    }

    [Fact]
    public async Task TryAcquireAsync_OldestCanvasDoesNotFit_AdmitsSmallerRenderAndRecoversAfterCancellation()
    {
        var limiter = new RasterRenderCapacityLimiter(2, 1024, TimeSpan.FromSeconds(30));
        using var large = await limiter.TryAcquireAsync(16, 12, CancellationToken.None);
        using var small = await limiter.TryAcquireAsync(16, 4, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var blocked = limiter.TryAcquireAsync(12, 8, cancellation.Token).AsTask();
        var fitting = limiter.TryAcquireAsync(4, 4, CancellationToken.None).AsTask();

        small!.Dispose();

        using var granted = await fitting.WaitAsync(TimeSpan.FromSeconds(10));
        granted.Should().NotBeNull();
        blocked.IsCompleted.Should().BeFalse();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);

        large!.Dispose();
        granted!.Dispose();
        using var restored = await limiter.TryAcquireAsync(16, 16, CancellationToken.None);
        restored.Should().NotBeNull();
    }

    [Fact]
    public async Task TryAcquireAsync_WaitsForReleasedSlotWithinTimeout()
    {
        var limiter = new RasterRenderCapacityLimiter(
            maxConcurrentRenders: 1,
            maxReservedBytes: 1024,
            // Release, not the timeout, must wake the waiter; the generous bounds only absorb
            // thread-pool delay on a busy runner. The timeout path is covered separately.
            acquireTimeout: TimeSpan.FromSeconds(30));

        await using var firstLease = await limiter.TryAcquireAsync(1, 1, CancellationToken.None);
        firstLease.Should().NotBeNull();

        var pendingAcquire = limiter.TryAcquireAsync(1, 1, CancellationToken.None).AsTask();

        await firstLease!.DisposeAsync();
        await pendingAcquire.WaitAsync(TimeSpan.FromSeconds(10));

        await using var secondLease = await pendingAcquire;
        secondLease.Should().NotBeNull();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenTimeoutExpires_ReturnsNull()
    {
        var limiter = new RasterRenderCapacityLimiter(
            maxConcurrentRenders: 1,
            maxReservedBytes: 1024,
            acquireTimeout: TimeSpan.FromMilliseconds(10));

        await using var firstLease = await limiter.TryAcquireAsync(1, 1, CancellationToken.None);
        firstLease.Should().NotBeNull();

        await Task.Delay(25);

        var secondLease = await limiter.TryAcquireAsync(1, 1, CancellationToken.None);
        secondLease.Should().BeNull();
    }

    [Fact]
    public async Task TryAcquireAsync_AnonymousCallersRenderingLargeImages_LeaveCapacityForSignedInCallers()
    {
        var limiter = new RasterRenderCapacityLimiter();
        for (var source = 1; source <= 8; source++)
        {
            using var anonymous = WorkCaller.Begin(WorkCaller.Anonymous($"203.0.113.{source}"));
            await limiter.TryAcquireAsync(4096, 4096, CancellationToken.None);
        }

        using var signedIn = WorkCaller.Begin(WorkCaller.SignedIn("reader"));
        await using var lease = await limiter.TryAcquireAsync(4096, 4096, CancellationToken.None);

        lease.Should().NotBeNull();
    }
}

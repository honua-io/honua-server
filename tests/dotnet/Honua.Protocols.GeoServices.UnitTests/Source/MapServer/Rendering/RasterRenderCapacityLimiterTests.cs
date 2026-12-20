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
            using var anonymous = WorkCaller.Begin(new WorkCaller($"203.0.113.{source}", IsSignedIn: false));
            await limiter.TryAcquireAsync(4096, 4096, CancellationToken.None);
        }

        using var signedIn = WorkCaller.Begin(new WorkCaller("reader", IsSignedIn: true));
        await using var lease = await limiter.TryAcquireAsync(4096, 4096, CancellationToken.None);

        lease.Should().NotBeNull();
    }
}

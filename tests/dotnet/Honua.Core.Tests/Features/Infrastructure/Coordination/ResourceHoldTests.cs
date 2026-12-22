// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;

namespace Honua.Core.Tests.Features.Infrastructure.Coordination;

public sealed class ResourceHoldTests
{
    [UnitTest]
    public async Task TryTakeAsync_HeldElsewhere_WaitsForTheReleaseAndLeavesOtherResourcesFree()
    {
        var leases = new InMemoryLeaseStore();
        var first = await TakeAsync(leases, "a");

        var waiting = TakeAsync(leases, "a");
        await using var other = await TakeAsync(leases, "b");
        other.Should().NotBeNull();
        waiting.IsCompleted.Should().BeFalse();
        await first!.DisposeAsync();

        await using var second = await waiting;
        second.Should().NotBeNull();
    }

    [UnitTest]
    public async Task TryTakeAsync_HeldPastTheWaitLimit_ReturnsNull()
    {
        var leases = new InMemoryLeaseStore();
        await using var held = await TakeAsync(leases, "a");

        (await TakeAsync(leases, "a")).Should().BeNull();
    }

    [UnitTest]
    public async Task TryTakeAsync_StoringTheLeaseTookLongerThanTheWorkLimit_GivesItBackAndStartsAgain()
    {
        var clock = new ShiftedClock();
        var leases = new SlowFirstAcquire(clock);

        await using var hold = await ResourceHold.TryTakeAsync(new(leases, "a") { Clock = clock }, CancellationToken.None);

        hold.Should().NotBeNull();
        hold!.WorkToken.IsCancellationRequested.Should().BeFalse();
        leases.Calls.Should().Equal("acquire", "release", "acquire");
    }

    private static Task<ResourceHold?> TakeAsync(InMemoryLeaseStore leases, string resource)
        => ResourceHold.TryTakeAsync(new(leases, resource), CancellationToken.None);

    private sealed class ShiftedClock : TimeProvider
    {
        public TimeSpan Shift { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Shift.Ticks;
    }

    private sealed class SlowFirstAcquire(ShiftedClock clock) : ILeaseStore
    {
        private readonly InMemoryLeaseStore _inner = new();

        public List<string> Calls { get; } = [];

        public Task<bool> TryAcquireAsync(LeaseClaim claim, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            clock.Shift += Calls.Count == 0 ? TimeSpan.FromMinutes(3) : TimeSpan.Zero;
            Calls.Add("acquire");
            return _inner.TryAcquireAsync(claim, duration, cancellationToken);
        }

        public Task<bool> RenewAsync(LeaseClaim claim, TimeSpan duration, CancellationToken cancellationToken = default)
            => _inner.RenewAsync(claim, duration, cancellationToken);

        public Task ReleaseAsync(LeaseClaim claim, CancellationToken cancellationToken = default)
        {
            Calls.Add("release");
            return _inner.ReleaseAsync(claim, cancellationToken);
        }
    }
}

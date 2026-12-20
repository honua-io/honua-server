// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Core.Tests.Infrastructure.Admission;

[Trait("Tier", "Fast")]
public sealed class FairShareGateTests
{
    private static readonly FairShareWait LongWait = new(TimeSpan.FromSeconds(30), 16);

    [UnitTheory]
    [InlineData(4, 2)]
    [InlineData(8, 4)]
    [InlineData(16, 8)]
    public void AnonymousCallersTogether_HoldAtMostHalf_AndSignedInCallersStillEnter(int slots, int anonymousShare)
    {
        var gate = new FairShareGate(slots);

        var anonymous = Enumerable.Range(0, slots * 2).Count(source => Enter(gate, Anonymous(source)) is not null);
        var signedIn = Enumerable.Range(0, slots - anonymousShare).Count(user => Enter(gate, SignedIn(user)) is not null);

        anonymous.Should().Be(anonymousShare);
        signedIn.Should().Be(slots - anonymousShare);
    }

    [UnitTheory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    public void OneSignedInCallerAndAnonymousCallers_LeaveRoomForAnotherSignedInCaller(int slots)
    {
        var gate = new FairShareGate(slots);
        for (var attempt = 0; attempt < slots * 2; attempt++)
        {
            Enter(gate, SignedIn(1));
            Enter(gate, Anonymous(attempt));
        }

        Enter(gate, SignedIn(2)).Should().NotBeNull();
    }

    [UnitTest]
    public async Task PoolOfOne_IsKeptForSignedInCallers()
    {
        var gate = new FairShareGate(1);

        Enter(gate, Anonymous(1)).Should().BeNull();
        (await Wait(gate, Anonymous(2))).Should().BeNull();
        Enter(gate, SignedIn(1)).Should().NotBeNull();
    }

    [UnitTest]
    public void OneAnonymousCaller_LeavesRoomForAnother()
    {
        var gate = new FairShareGate(4);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Enter(gate, Anonymous(1));
        }

        Enter(gate, Anonymous(2)).Should().NotBeNull();
    }

    [UnitTest]
    public void ReservedBytes_AreSharedTheSameWay()
    {
        var gate = new FairShareGate(slots: 16, bytes: 256);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Enter(gate, Anonymous(1), 64);
            Enter(gate, Anonymous(2), 64);
        }

        Enter(gate, Anonymous(3), 64).Should().BeNull();
        Enter(gate, SignedIn(1), 128).Should().NotBeNull();
    }

    [UnitTest]
    public async Task FreedSlot_GoesToTheWaiterHoldingFewest()
    {
        var gate = new FairShareGate(2);
        var serverWork = gate.TryEnter();
        Enter(gate, SignedIn(1)).Should().NotBeNull();
        var busyCaller = Wait(gate, SignedIn(1));
        var idleCaller = Wait(gate, SignedIn(2));

        serverWork!.Dispose();

        (await idleCaller.WaitAsync(TimeSpan.FromSeconds(10))).Should().NotBeNull();
        busyCaller.IsCompleted.Should().BeFalse();
    }

    [UnitTest]
    public async Task WaitingRoom_FilledByAnonymousCallers_StillAcceptsSignedInCallers()
    {
        var gate = new FairShareGate(4);
        var held = Enumerable.Range(0, 4).Select(_ => gate.TryEnter()).ToArray();
        var wait = new FairShareWait(TimeSpan.FromSeconds(30), MaxWaiting: 4);
        var anonymous = Enumerable.Range(0, 8).Select(source => Wait(gate, Anonymous(source), wait)).ToArray();
        var signedIn = Wait(gate, SignedIn(1), wait);

        anonymous.Count(static waiter => !waiter.IsCompleted).Should().Be(2);
        signedIn.IsCompleted.Should().BeFalse();

        held[0]!.Dispose();
        (await signedIn.WaitAsync(TimeSpan.FromSeconds(10))).Should().NotBeNull();
    }

    [UnitTest]
    public async Task WaitingRoom_FilledByOneSignedInCaller_StillAcceptsAnotherSignedInCaller()
    {
        var gate = new FairShareGate(1);
        var held = gate.TryEnter();
        var wait = new FairShareWait(TimeSpan.FromSeconds(30), MaxWaiting: 4);
        var busy = Enumerable.Range(0, 4).Select(_ => Wait(gate, SignedIn(1), wait)).ToArray();
        var other = Wait(gate, SignedIn(2), wait);

        var queued = busy.Where(static waiter => !waiter.IsCompleted).ToArray();
        queued.Should().HaveCount(2);
        other.IsCompleted.Should().BeFalse();

        held!.Dispose();
        (await queued[0].WaitAsync(TimeSpan.FromSeconds(10))).Should().NotBeNull();
    }

    [UnitTest]
    public async Task WaitEndingAsTheSlotIsFreed_EitherHoldsTheSlotOrLeavesItFree()
    {
        var gate = new FairShareGate(1);
        var shortWait = new FairShareWait(TimeSpan.FromMilliseconds(1), MaxWaiting: 1);
        for (var attempt = 0; attempt < 500; attempt++)
        {
            var held = gate.TryEnter();
            var waiting = gate.EnterAsync(0, shortWait, CancellationToken.None).AsTask();
            Thread.SpinWait(attempt * 50);
            held!.Dispose();

            (await waiting)?.Dispose();

            using var free = gate.TryEnter();
            free.Should().NotBeNull($"attempt {attempt} must not leave the slot held");
        }
    }

    [UnitTest]
    public async Task CancelledWait_LeavesNothingReserved()
    {
        var gate = new FairShareGate(1);
        var held = gate.TryEnter();
        using var cancellation = new CancellationTokenSource();
        var waiting = gate.EnterAsync(0, LongWait, cancellation.Token).AsTask();

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        held!.Dispose();

        gate.TryEnter().Should().NotBeNull();
    }

    private static FairShareLease? Enter(FairShareGate gate, WorkCaller caller, long bytes = 0)
    {
        using var scope = WorkCaller.Begin(caller);
        return gate.TryEnter(bytes);
    }

    private static Task<FairShareLease?> Wait(FairShareGate gate, WorkCaller caller, FairShareWait? wait = null)
    {
        using var scope = WorkCaller.Begin(caller);
        return gate.EnterAsync(0, wait ?? LongWait, CancellationToken.None).AsTask();
    }

    private static WorkCaller Anonymous(int source) => new($"203.0.113.{source}", IsSignedIn: false);

    private static WorkCaller SignedIn(int user) => new($"user-{user}", IsSignedIn: true);
}

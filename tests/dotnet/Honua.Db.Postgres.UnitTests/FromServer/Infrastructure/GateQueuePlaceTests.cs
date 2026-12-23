// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Infrastructure;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class GateQueuePlaceTests
{
    [UnitTest]
    public async Task WaitAsync_KeptPlace_IsAdmittedBeforeEarlierArrivalsWithinTheLimit()
    {
        using var gate = SingleSlotGate();
        var place = new GateQueuePlace(gate);
        (await place.WaitAsync(CancellationToken.None)).Should().BeTrue();
        place.Keep();
        var arrival = gate.WaitAsync(CancellationToken.None);
        var followUp = place.WaitAsync(CancellationToken.None);
        gate.GetPressure().QueuedWaiters.Should().Be(2);
        gate.GetSnapshot().QueuedWaiters.Should().Be(2);

        gate.Release();

        (await followUp).Should().BeTrue();
        arrival.IsCompleted.Should().BeFalse("a follow-up step takes a slot instead of bypassing the limit");
        gate.GetPressure().InFlight.Should().Be(1);
        gate.Release();
        (await arrival).Should().BeTrue();
        gate.Release();
    }

    [UnitTest]
    public async Task WaitAsync_AfterTheRead_StartsAtTheBackAgain()
    {
        using var gate = SingleSlotGate();
        var place = new GateQueuePlace(gate);
        await TakeStepAsync(gate, place);
        place.Keep();
        (await place.WaitAsync(CancellationToken.None)).Should().BeTrue();

        await AssertWaitsBehindArrivalAsync(gate, place);
    }

    [UnitTest]
    public async Task WaitAsync_EveryStepKeepsThePlace_StartsAtTheBackAfterTheStepLimit()
    {
        using var gate = SingleSlotGate();
        var place = new GateQueuePlace(gate);
        for (var step = 0; step < GateQueuePlace.MaxFollowUpSteps; step++)
        {
            await TakeStepAsync(gate, place);
            place.Keep();
        }

        (await place.WaitAsync(CancellationToken.None)).Should().BeTrue();
        place.Keep();

        await AssertWaitsBehindArrivalAsync(gate, place);
    }

    [UnitTest]
    public async Task WaitAsync_KeptPlaceWithNoFreeSlot_TimesOutLikeAnyWaiter()
    {
        using var gate = new QueryConcurrencyGate(new ConnectionLimits
        {
            MaxConcurrentQueries = 1,
            ConnectionAcquisitionTimeoutSeconds = 0
        });
        var place = new GateQueuePlace(gate);
        (await place.WaitAsync(CancellationToken.None)).Should().BeTrue();
        place.Keep();

        (await place.WaitAsync(CancellationToken.None)).Should().BeFalse();

        gate.GetPressure().WindowedAcquisitionTimeouts.Should().Be(1);
        gate.GetPressure().QueuedWaiters.Should().Be(0);
        gate.Release();
        gate.AvailableSlots.Should().Be(1);
    }

    [UnitTest]
    public async Task WaitAsync_CanceledKeptPlace_LeavesTheQueue()
    {
        using var gate = SingleSlotGate();
        var place = new GateQueuePlace(gate);
        (await place.WaitAsync(CancellationToken.None)).Should().BeTrue();
        place.Keep();
        using var cancellation = new CancellationTokenSource();
        var followUp = place.WaitAsync(cancellation.Token);

        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => followUp);
        gate.GetPressure().QueuedWaiters.Should().Be(0);
        gate.Release();
        gate.AvailableSlots.Should().Be(1);
    }

    private static QueryConcurrencyGate SingleSlotGate()
        => new(new ConnectionLimits { MaxConcurrentQueries = 1 });

    private static async Task TakeStepAsync(QueryConcurrencyGate gate, GateQueuePlace place)
    {
        (await place.WaitAsync(CancellationToken.None)).Should().BeTrue();
        gate.Release();
    }

    // The caller holds the only slot.
    private static async Task AssertWaitsBehindArrivalAsync(QueryConcurrencyGate gate, GateQueuePlace place)
    {
        var arrival = gate.WaitAsync(CancellationToken.None);
        var next = place.WaitAsync(CancellationToken.None);
        gate.Release();
        (await arrival).Should().BeTrue();
        next.IsCompleted.Should().BeFalse();
        gate.Release();
        (await next).Should().BeTrue();
        gate.Release();
    }
}

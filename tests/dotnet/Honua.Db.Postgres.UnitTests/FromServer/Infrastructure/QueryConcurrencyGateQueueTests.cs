// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Infrastructure;

[Protocol(TestProtocols.TestQuality)]
public sealed class QueryConcurrencyGateQueueTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task WaitAsync_ImmediateAdmissionWithoutRuntimeTune_DoesNotReadQueueClock()
    {
        var clock = new FrozenClock();
        using var gate = new QueryConcurrencyGate(new ConnectionLimits { MaxConcurrentQueries = 1 }, clock);
        var clockRead = false;
        clock.OnNextTimestamp = () => clockRead = true;

        (await gate.WaitAsync(CancellationToken.None)).Should().BeTrue();

        clockRead.Should().BeFalse();
        gate.GetSnapshot().QueueWaitEwmaMs.Should().Be(0);
        gate.Release();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task WaitAsync_TimeoutWhileSaturated_DropsWaiterAndRecordsTimeoutBeforeRelease()
    {
        using var gate = new QueryConcurrencyGate(new ConnectionLimits
        {
            MaxConcurrentQueries = 1,
            ConnectionAcquisitionTimeoutSeconds = 0
        });

        (await gate.WaitAsync(CancellationToken.None)).Should().BeTrue();
        (await gate.WaitAsync(CancellationToken.None)).Should().BeFalse();

        var pressure = gate.GetPressure();
        pressure.InFlight.Should().Be(1);
        pressure.QueuedWaiters.Should().Be(0);
        pressure.WindowedAcquisitionTimeouts.Should().Be(1);
        gate.GetSnapshot().QueuedWaiters.Should().Be(0);
        gate.Release();
        gate.AvailableSlots.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Release_CanceledQueue_DoesNotSuppressAdaptiveDecrease()
    {
        using var gate = new QueryConcurrencyGate(new ConnectionLimits
        {
            MaxConcurrentQueries = 2,
            AdaptiveConcurrencyEnabled = true,
            AdaptiveConcurrencyMinQueries = 1,
            AdaptiveConcurrencyInitialQueries = 2,
            AdaptiveConcurrencyTargetDurationMs = 100,
            AdaptiveConcurrencyUpdateIntervalMs = 0
        }, new FrozenClock());
        (await gate.WaitAsync(CancellationToken.None)).Should().BeTrue();
        (await gate.WaitAsync(CancellationToken.None)).Should().BeTrue();

        using var cancellation = new CancellationTokenSource();
        var first = gate.WaitAsync(cancellation.Token);
        var second = gate.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAsync<OperationCanceledException>(() => second);

        gate.Release(TimeSpan.FromMilliseconds(160));
        gate.CurrentLimit.Should().Be(1);
        gate.GetPressure().WindowedAcquisitionTimeouts.Should().Be(0);
        gate.Release();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task WaitAsync_CanceledMiddleWaiter_PreservesFifoAndHonorsConcurrentAdmission()
    {
        var clock = new FrozenClock();
        using var gate = new QueryConcurrencyGate(new ConnectionLimits { MaxConcurrentQueries = 1 }, clock);
        (await gate.WaitAsync(CancellationToken.None)).Should().BeTrue();
        using var admitted = new CancellationTokenSource();
        using var withdrawn = new CancellationTokenSource();
        var first = gate.WaitAsync(admitted.Token);
        var middle = gate.WaitAsync(withdrawn.Token);
        var last = gate.WaitAsync(CancellationToken.None);

        await withdrawn.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => middle);
        gate.GetPressure().QueuedWaiters.Should().Be(2);
        gate.GetSnapshot().QueuedWaiters.Should().Be(2);

        // Cancel the first caller while Release records its queue wait, after it has won the slot.
        clock.OnNextTimestamp = admitted.Cancel;
        gate.Release();
        admitted.IsCancellationRequested.Should().BeTrue();
        (await first).Should().BeTrue();
        last.IsCompleted.Should().BeFalse();
        gate.GetPressure().InFlight.Should().Be(1);
        gate.GetSnapshot().QueuedWaiters.Should().Be(1);

        gate.Release();
        (await last).Should().BeTrue();
        gate.Release();
        gate.AvailableSlots.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task WaitAsync_DisposalBeforeCancellation_ReportsDisposedGate()
    {
        var gate = new QueryConcurrencyGate(new ConnectionLimits { MaxConcurrentQueries = 1 });
        (await gate.WaitAsync(CancellationToken.None)).Should().BeTrue();
        using var cancellation = new CancellationTokenSource();
        var queued = gate.WaitAsync(cancellation.Token);

        gate.Dispose();
        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
    }

    private sealed class FrozenClock : TimeProvider
    {
        public Action? OnNextTimestamp { get; set; }

        public override long GetTimestamp()
        {
            var callback = OnNextTimestamp;
            OnNextTimestamp = null;
            callback?.Invoke();
            return 0;
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Infrastructure.Rendering;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.Query)]
public sealed class HeavyWorkAdmissionGateFailureTests
{
    [UnitTest]
    public async Task TryAcquireAsync_WhenProbeThrowsAfterWait_ReturnsGrantedSlot()
    {
        var probe = new FaultingProbe();
        var options = new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1, AcquireTimeoutMs = 5_000 };
        using var gate = new HeavyWorkAdmissionGate(options, probe);
        using var active = await gate.TryAcquireAsync("wms.getmap");
        var waiting = gate.TryAcquireAsync("wms.getmap").AsTask();
        gate.WaitingOperations.Should().Be(1);

        probe.Failure = new InvalidOperationException("Post-wait sample failed");
        active.Dispose();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => waiting);
        failure.Should().BeSameAs(probe.Failure);

        probe.Failure = null;
        await AssertRecoveredAsync(gate);
    }

    [UnitTheory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task TryAcquireAsync_WhenActiveMetricThrows_ReturnsSlotAndBalancesCount(int failingDelta)
    {
        var probe = new FakeMemoryPressureProbe(500, 1_000);
        var options = new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1 };
        using var meters = new IsolatedMeterFactory();
        using var telemetry = new HeavyWorkAdmissionTelemetry(probe, HeavyWorkTestLogger.Create(), meters);
        using var gate = new HeavyWorkAdmissionGate(options, probe, telemetry);
        var expected = new InvalidOperationException("Active metric failed");

        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = (instrument, subscriber) =>
            {
                if (meters.OwnsMeter(instrument.Meter) && instrument.Name == HeavyWorkAdmissionTelemetry.ActiveConcurrencyMetricName)
                {
                    subscriber.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<int>((_, delta, _, _) =>
            {
                if (delta == failingDelta)
                {
                    throw expected;
                }
            });
            listener.Start();
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using var decision = await gate.TryAcquireAsync("wms.getmap");
                decision.IsAdmitted.Should().BeTrue();
            });
            failure.Should().BeSameAs(expected);
        }

        await AssertRecoveredAsync(gate);
    }

    private static async Task AssertRecoveredAsync(HeavyWorkAdmissionGate gate)
    {
        gate.WaitingOperations.Should().Be(0);
        gate.ActiveOperations.Should().Be(0);
        using var recovered = await gate.TryAcquireImmediatelyAsync("wms.getmap", CancellationToken.None);
        recovered.IsAdmitted.Should().BeTrue();
    }

    private sealed class FaultingProbe : IMemoryPressureProbe
    {
        internal Exception? Failure { get; set; }

        public MemoryPressureSnapshot Sample() => Failure is { } failure ? throw failure : new(500, 1_000);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Infrastructure.Rendering;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.Query)]
public sealed class HeavyWorkAdmissionGateTests
{
    private const long TwoGiB = 2L * 1024L * 1024L * 1024L;

    public static TheoryData<ConcurrencySizingCase> ConcurrencySizingCases =>
        new()
        {
            new ConcurrencySizingCase { ConfiguredMax = 0, AvailableBytes = 2L * 1024L * 1024L * 1024L, ProcessorCount = 1, Expected = 2 },
            new ConcurrencySizingCase { ConfiguredMax = 0, AvailableBytes = 4L * 1024L * 1024L * 1024L, ProcessorCount = 2, Expected = 4 },
            new ConcurrencySizingCase { ConfiguredMax = 0, AvailableBytes = 8L * 1024L * 1024L * 1024L, ProcessorCount = 4, Expected = 8 },
            new ConcurrencySizingCase { ConfiguredMax = 0, AvailableBytes = 1L * 1024L * 1024L * 1024L, ProcessorCount = 4, Expected = 2 },
            new ConcurrencySizingCase { ConfiguredMax = 0, AvailableBytes = 64L * 1024L * 1024L * 1024L, ProcessorCount = 16, Expected = 16 },
            new ConcurrencySizingCase { ConfiguredMax = 6, AvailableBytes = 2L * 1024L * 1024L * 1024L, ProcessorCount = 1, Expected = 6 }
        };

    [UnitTheory]
    [MemberData(nameof(ConcurrencySizingCases))]
    public void ResolveEffectiveConcurrency_SizesAdaptivelyForContainerAndOverrides(ConcurrencySizingCase testCase)
    {
        var actual = HeavyWorkAdmissionGate.ResolveEffectiveConcurrency(
            testCase.ConfiguredMax,
            testCase.AvailableBytes,
            testCase.ProcessorCount);

        actual.Should().Be(testCase.Expected);
    }

    [UnitTest]
    public async Task TryAcquireAsync_WhenMemoryBelowHighWaterMark_AdmitsAndReleasesIdempotently()
    {
        var probe = new FakeMemoryPressureProbe(memoryLoadBytes: TwoGiB / 2, totalAvailableMemoryBytes: TwoGiB);
        using var gate = new HeavyWorkAdmissionGate(
            new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 2, MemoryHighWaterMarkRatio = 0.85 },
            probe);

        var decision = await gate.TryAcquireAsync("mapserver.export");

        decision.IsAdmitted.Should().BeTrue();
        decision.ShedReason.Should().Be(HeavyWorkShedReason.None);
        decision.RetryAfterSeconds.Should().BeNull();
        gate.ActiveOperations.Should().Be(1);

        decision.Dispose();
        decision.Dispose();
        gate.ActiveOperations.Should().Be(0);
    }

    [UnitTest]
    public async Task TryAcquireAsync_WhenMemoryReachesHighWaterMark_ShedsImmediatelyAndRecoversOnDrain()
    {
        var probe = new FakeMemoryPressureProbe(
            memoryLoadBytes: (long)(TwoGiB * 0.86),
            totalAvailableMemoryBytes: TwoGiB);
        var logger = HeavyWorkTestLogger.Create();
        using var telemetry = new HeavyWorkAdmissionTelemetry(probe, logger);
        using var gate = new HeavyWorkAdmissionGate(
            new HeavyWorkAdmissionOptions
            {
                MaxConcurrentOperations = 4,
                MemoryHighWaterMarkRatio = 0.85,
                MemoryPressureRetryAfterSeconds = 7
            },
            probe,
            telemetry);

        var shed = await gate.TryAcquireAsync("wms.getmap");

        shed.IsAdmitted.Should().BeFalse();
        shed.ShedReason.Should().Be(HeavyWorkShedReason.MemoryPressure);
        shed.RetryAfterSeconds.Should().Be(7);
        shed.Lease.Should().BeNull();
        gate.ActiveOperations.Should().Be(0);
        HeavyWorkTestLogger.GetEventIds(logger).Should().Contain(3474);

        probe.SetLoadRatio(0.65);

        await using var recovered = await gate.TryAcquireAsync("wms.getmap");
        recovered.IsAdmitted.Should().BeTrue();
        gate.ActiveOperations.Should().Be(1);
        HeavyWorkTestLogger.GetEventIds(logger).Should().Contain(3476);
    }

    [UnitTest]
    public async Task TryAcquireAsync_WhenConcurrencySaturated_ShedsExcessAndRecoversAfterDrain()
    {
        var probe = new FakeMemoryPressureProbe(memoryLoadBytes: TwoGiB / 4, totalAvailableMemoryBytes: TwoGiB);
        var logger = HeavyWorkTestLogger.Create();
        using var telemetry = new HeavyWorkAdmissionTelemetry(probe, logger);
        using var gate = new HeavyWorkAdmissionGate(
            new HeavyWorkAdmissionOptions
            {
                MaxConcurrentOperations = 2,
                AcquireTimeoutMs = 0,
                RetryAfterSeconds = 3
            },
            probe,
            telemetry);

        var first = await gate.TryAcquireAsync("staticmap.render");
        var second = await gate.TryAcquireAsync("zarr.tile");
        var excess = await gate.TryAcquireAsync("imageserver.export");

        first.IsAdmitted.Should().BeTrue();
        second.IsAdmitted.Should().BeTrue();
        excess.IsAdmitted.Should().BeFalse();
        excess.ShedReason.Should().Be(HeavyWorkShedReason.ConcurrencyLimit);
        excess.RetryAfterSeconds.Should().Be(3);
        gate.ActiveOperations.Should().Be(2);
        HeavyWorkTestLogger.GetEventIds(logger).Should().Contain(3475);

        first.Dispose();
        second.Dispose();
        gate.ActiveOperations.Should().Be(0);

        await using var afterDrain = await gate.TryAcquireAsync("imageserver.export");
        afterDrain.IsAdmitted.Should().BeTrue();
        HeavyWorkTestLogger.GetEventIds(logger).Should().Contain(3476);
    }

    [UnitTest]
    public async Task TryAcquireAsync_UnderConcurrentBurstLoad_CapsActiveConcurrencyAndDrainsCleanly()
    {
        var probe = new FakeMemoryPressureProbe(memoryLoadBytes: TwoGiB / 4, totalAvailableMemoryBytes: TwoGiB);
        using var gate = new HeavyWorkAdmissionGate(
            new HeavyWorkAdmissionOptions
            {
                MaxConcurrentOperations = 4,
                AcquireTimeoutMs = 0,
                MemoryHighWaterMarkRatio = 0.85
            },
            probe);
        var burst = new HeavyWorkBurstHarness(gate, targetConcurrency: 4);

        await burst.RunAsync(totalRequests: 48);

        burst.PeakActive.Should().BeLessThanOrEqualTo(4);
        burst.AdmittedCount.Should().BeGreaterThanOrEqualTo(4);
        burst.ShedCount.Should().BeGreaterThan(0);
        gate.ActiveOperations.Should().Be(0);

        await using var postBurst = await gate.TryAcquireAsync("mapserver.export");
        postBurst.IsAdmitted.Should().BeTrue();
    }

    [UnitTest]
    public async Task TryAcquireAsync_QueueSmallerThanActiveLimit_ShedsExcessImmediately()
    {
        var options = new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 2, MaxQueuedOperations = 1, AcquireTimeoutMs = 5_000 };
        using var gate = new HeavyWorkAdmissionGate(options, new FakeMemoryPressureProbe(TwoGiB / 2, TwoGiB));
        using var first = await gate.TryAcquireAsync("mapserver.export");
        using var second = await gate.TryAcquireAsync("wms.getmap");
        var pending = gate.TryAcquireAsync("wms.getmap").AsTask();
        var excess = gate.TryAcquireAsync("staticmap.render").AsTask();
        excess.IsCompletedSuccessfully.Should().BeTrue();
        using var shed = await excess;
        shed.ShedReason.Should().Be(HeavyWorkShedReason.ConcurrencyLimit);

        second.Dispose();
        using var admitted = await pending;
        admitted.IsAdmitted.Should().BeTrue();
        gate.ActiveOperations.Should().Be(2);
    }

    [UnitTest]
    public async Task TryAcquireAsync_WhenWaitIsCancelled_FreesQueuePositionForNextRequest()
    {
        var probe = new FakeMemoryPressureProbe(TwoGiB / 2, TwoGiB);
        using var gate = CreateWaitingGate(probe);
        using var cancellation = new CancellationTokenSource();
        using var active = await gate.TryAcquireAsync("wms.getmap");
        var waiting = gate.TryAcquireAsync("wms.getmap", cancellation.Token).AsTask();

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        var replacement = gate.TryAcquireAsync("wms.getmap").AsTask();
        replacement.IsCompleted.Should().BeFalse();
        active.Dispose();
        using var admitted = await replacement;
        admitted.IsAdmitted.Should().BeTrue();
        gate.ActiveOperations.Should().Be(1);
    }

    [UnitTest]
    public async Task TryAcquireAsync_WithWaitEnabledAndCancelledToken_NeverConsumesFreeSlot()
    {
        var probe = new FakeMemoryPressureProbe(TwoGiB / 2, TwoGiB);
        using var gate = CreateWaitingGate(probe);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gate.TryAcquireAsync("wms.getmap", new CancellationToken(canceled: true)).AsTask());

        gate.ActiveOperations.Should().Be(0);
        using var recovered = await gate.TryAcquireAsync("wms.getmap");
        recovered.IsAdmitted.Should().BeTrue();
    }

    [UnitTest]
    public async Task TryAcquireAsync_WhenWaitExpires_AllowsSubsequentRequestToWait()
    {
        var probe = new FakeMemoryPressureProbe(TwoGiB / 2, TwoGiB);
        var options = new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1, AcquireTimeoutMs = 10 };
        using var gate = new HeavyWorkAdmissionGate(options, probe);
        using var active = await gate.TryAcquireAsync("wms.getmap");

        using var expired = await gate.TryAcquireAsync("wms.getmap");
        expired.ShedReason.Should().Be(HeavyWorkShedReason.ConcurrencyLimit);

        options.AcquireTimeoutMs = 5_000;
        var waiting = gate.TryAcquireAsync("wms.getmap").AsTask();
        waiting.IsCompleted.Should().BeFalse();
        active.Dispose();
        using var admitted = await waiting;
        admitted.IsAdmitted.Should().BeTrue();
    }

    [UnitTest]
    public async Task TryAcquireAsync_WhenMemoryPressureRisesDuringWait_ShedsAndReturnsSlot()
    {
        var probe = new FakeMemoryPressureProbe(TwoGiB / 2, TwoGiB);
        using var gate = CreateWaitingGate(probe);
        using var active = await gate.TryAcquireAsync("wms.getmap");
        var waiting = gate.TryAcquireAsync("wms.getmap").AsTask();

        probe.SetLoadRatio(0.95);
        active.Dispose();
        using var shed = await waiting;

        shed.ShedReason.Should().Be(HeavyWorkShedReason.MemoryPressure);
        gate.ActiveOperations.Should().Be(0);
        probe.SetLoadRatio(0.5);
        using var recovered = await gate.TryAcquireAsync("wms.getmap");
        recovered.IsAdmitted.Should().BeTrue();
    }

    [UnitTest]
    public async Task TryAcquireAsync_WithWaitEnabledAndFreeSlot_SamplesMemoryOnce()
    {
        var probe = new FakeMemoryPressureProbe(TwoGiB / 2, TwoGiB);
        using var gate = CreateWaitingGate(probe);
        var before = probe.SampleCount;

        using var lease = await gate.TryAcquireAsync("wms.getmap");

        lease.IsAdmitted.Should().BeTrue();
        probe.SampleCount.Should().Be(before + 1);
    }

    [UnitTest]
    public async Task TryAcquireAsync_WhenDisabled_BypassesMemoryAndConcurrencyGates()
    {
        var probe = new FakeMemoryPressureProbe(
            memoryLoadBytes: (long)(TwoGiB * 0.99),
            totalAvailableMemoryBytes: TwoGiB);
        using var gate = new HeavyWorkAdmissionGate(
            new HeavyWorkAdmissionOptions { Enabled = false, MaxConcurrentOperations = 1 },
            probe);

        var first = await gate.TryAcquireAsync("wms.getmap");
        var second = await gate.TryAcquireAsync("wms.getmap");

        first.IsAdmitted.Should().BeTrue();
        second.IsAdmitted.Should().BeTrue();
        gate.ActiveOperations.Should().Be(0);
    }

    [UnitTest]
    public async Task TryAcquireAsync_EmitsOpenTelemetryMetricsForAdmittedShedActiveAndMemoryRatio()
    {
        var probe = new FakeMemoryPressureProbe(memoryLoadBytes: TwoGiB / 2, totalAvailableMemoryBytes: TwoGiB);
        var logger = HeavyWorkTestLogger.Create();
        using var meterFactory = new IsolatedMeterFactory();
        using var recorder = new HeavyWorkMetricRecorder(meterFactory);
        using var telemetry = new HeavyWorkAdmissionTelemetry(probe, logger, meterFactory);
        using var gate = new HeavyWorkAdmissionGate(
            new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1, MemoryHighWaterMarkRatio = 0.85 },
            probe,
            telemetry);

        var lease = await gate.TryAcquireAsync("zarr.tile");
        var shedConcurrency = await gate.TryAcquireAsync("zarr.tile");
        probe.SetLoadRatio(0.92);
        var shedMemory = await gate.TryAcquireAsync("zarr.tile");
        recorder.Observe();
        lease.Dispose();

        lease.IsAdmitted.Should().BeTrue();
        shedConcurrency.IsAdmitted.Should().BeFalse();
        shedMemory.IsAdmitted.Should().BeFalse();
        recorder.AdmittedCount.Should().Be(1);
        recorder.ShedReasons.Should().Contain("concurrency_limit");
        recorder.ShedReasons.Should().Contain("memory_pressure");
        recorder.ActiveDelta.Should().Be(0);
        recorder.ObservedMemoryRatio.Should().BeApproximately(0.92, 0.01);
    }

    [UnitTest]
    public void GcMemoryPressureProbe_CgroupV2_TracksLiveContainerWorkingSetIndependentlyOfGc()
    {
        var tempRoot = Directory.CreateTempSubdirectory("honua-cgroup-v2-");
        try
        {
            File.WriteAllText(Path.Join(tempRoot.FullName, "memory.max"), "2147483648\n");
            File.WriteAllText(Path.Join(tempRoot.FullName, "memory.current"), "1073741824\n");
            File.WriteAllText(Path.Join(tempRoot.FullName, "memory.stat"), "anon 966367641\ninactive_file 107374182\n");
            var probe = new GcMemoryPressureProbe(tempRoot.FullName, TimeSpan.Zero);

            var initial = probe.Sample();
            initial.TotalAvailableMemoryBytes.Should().Be(TwoGiB);
            initial.LoadRatio.Should().BeApproximately(0.45, 0.01);

            File.WriteAllText(Path.Join(tempRoot.FullName, "memory.current"), "1986422374\n");
            var spiked = probe.Sample();
            spiked.LoadRatio.Should().BeApproximately(0.875, 0.01);

            File.WriteAllText(Path.Join(tempRoot.FullName, "memory.current"), "858993459\n");
            var drained = probe.Sample();
            drained.LoadRatio.Should().BeApproximately(0.35, 0.01);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [UnitTest]
    public void GcMemoryPressureProbe_WhenCgroupUnlimited_FallsBackToProcessWorkingSet()
    {
        var tempRoot = Directory.CreateTempSubdirectory("honua-cgroup-max-");
        try
        {
            File.WriteAllText(Path.Join(tempRoot.FullName, "memory.max"), "max\n");
            var probe = new GcMemoryPressureProbe(tempRoot.FullName, TimeSpan.Zero);

            var sample = probe.Sample();

            sample.MemoryLoadBytes.Should().BeGreaterThan(0);
            sample.TotalAvailableMemoryBytes.Should().BeGreaterThan(0);
            sample.LoadRatio.Should().BeInRange(0d, 1d);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [UnitTheory]
    [InlineData(null, 250)]
    [InlineData(0, 0)]
    [InlineData(10, 10)]
    [InlineData(5_000, 5_000)]
    public void ResolveAcquireTimeoutMs_OperationDefault_AppliesOnlyWhenSettingIsAbsent(
        int? configuredTimeoutMs, int expectedTimeoutMs)
    {
        var options = new HeavyWorkAdmissionOptions();
        if (configuredTimeoutMs.HasValue)
        {
            options.AcquireTimeoutMs = configuredTimeoutMs.Value;
        }

        options.AcquireTimeoutMs.Should().Be(configuredTimeoutMs ?? 0);
        options.ResolveAcquireTimeoutMs(250).Should().Be(expectedTimeoutMs);
    }

    [UnitTheory]
    [InlineData(-1)]
    [InlineData(257)]
    public void OptionsValidate_OutOfRangeValues_ReportsFailures(int queueLimit)
    {
        var options = new HeavyWorkAdmissionOptions
        {
            MaxConcurrentOperations = -1,
            MaxQueuedOperations = queueLimit,
            MemoryHighWaterMarkRatio = 1.05,
            AcquireTimeoutMs = -5,
            RetryAfterSeconds = 0,
            MemoryPressureRetryAfterSeconds = 500
        };
        var failures = new List<string>();

        options.Validate(failures);

        failures.Should().HaveCount(6).And.Contain("HeavyWork.MaxQueuedOperations must be between 0 and 256.");
    }

    [UnitTest]
    public async Task TryAcquireAsync_AnonymousCallersAtTheirShare_SignedInCallerIsStillAdmitted()
    {
        var options = new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 4, AcquireTimeoutMs = 0 };
        using var gate = new HeavyWorkAdmissionGate(options, new FakeMemoryPressureProbe(TwoGiB / 2, TwoGiB));
        for (var source = 1; source <= 8; source++)
        {
            using var anonymous = WorkCaller.Begin(new WorkCaller($"203.0.113.{source}", IsSignedIn: false));
            await gate.TryAcquireAsync("imageserver.tile");
        }

        using var signedIn = WorkCaller.Begin(new WorkCaller("reader", IsSignedIn: true));
        using var decision = await gate.TryAcquireAsync("imageserver.tile");

        decision.IsAdmitted.Should().BeTrue();
    }

    [UnitTest]
    public async Task TryAcquireAsync_CallerAtItsShare_WaitsForItsTurnByDefault()
    {
        using var gate = new HeavyWorkAdmissionGate(
            new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 2 },
            new FakeMemoryPressureProbe(TwoGiB / 2, TwoGiB));
        using var caller = WorkCaller.Begin(new WorkCaller("203.0.113.1", IsSignedIn: false));
        var first = await gate.TryAcquireAsync("imageserver.tile");

        var second = gate.TryAcquireAsync("imageserver.tile").AsTask();
        second.IsCompleted.Should().BeFalse();
        first.Dispose();

        using var admitted = await second;
        admitted.IsAdmitted.Should().BeTrue();
    }

    private static HeavyWorkAdmissionGate CreateWaitingGate(FakeMemoryPressureProbe probe)
        => new(new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1, AcquireTimeoutMs = 5_000 }, probe);
}

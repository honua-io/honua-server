// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed class SceneJobBudgetTests
{
    private static readonly SceneJobSource Source = new(SceneSourceKind.Model, Bytes: 10);

    private readonly RecordingSceneJobLedger _ledger = new();

    [UnitTest]
    public async Task RunAsync_WithoutPriorAdmission_AdmitsRunsAndClosesOnce()
    {
        var budget = CreateBudget();

        var result = await budget.RunAsync(Source, (_, _) => Task.FromResult("done"), CancellationToken.None);

        result.Should().Be("done");
        _ledger.Reservations.Should().ContainSingle().Which.SourceBytes.Should().Be(10);
        _ledger.Closures.Should().ContainSingle().Which.Outcome.Should().Be(SceneJobOutcome.Published);
    }

    [UnitTest]
    public async Task RunAsync_AfterAdmission_KeepsTheJobAndReplacesTheDeclaredSize()
    {
        var budget = CreateBudget();
        await budget.AdmitAsync(new SceneJobSource(SceneSourceKind.PointCloud, Bytes: 500), CancellationToken.None);

        await budget.RunAsync(
            new SceneJobSource(SceneSourceKind.Copc, Bytes: 20), (_, _) => Task.FromResult(true), CancellationToken.None);

        _ledger.Reservations.Select(reservation => reservation.JobId).Distinct().Should().ContainSingle();
        _ledger.Reservations[^1].SourceKind.Should().Be(SceneSourceKind.Copc);
        _ledger.Reservations[^1].SourceBytes.Should().Be(20);
    }

    [UnitTest]
    public async Task DisposeAsync_UnstartedBudget_ReleasesAdmittedCapacity()
    {
        var control = SceneJobTestSupport.CreateControl(new SceneBudgetOptions { MaxRunningJobs = 1, MaxAdmittedJobs = 1 }, _ledger);
        await using (var budget = new SceneJobBudget(control))
        {
            await budget.AdmitAsync(Source, CancellationToken.None);
        }

        (await control.AdmitAsync(Source, CancellationToken.None)).Should().NotBeNull();
        _ledger.Closures.Should().ContainSingle().Which.Outcome.Should().Be(SceneJobOutcome.Cancelled);
    }

    [UnitTest]
    public async Task AdmitAsync_CalledTwice_ClosesSecondLeaseWithoutLeakingCapacity()
    {
        var control = SceneJobTestSupport.CreateControl(new SceneBudgetOptions { MaxRunningJobs = 2, MaxAdmittedJobs = 2 }, _ledger);
        await using var budget = new SceneJobBudget(control);
        await budget.AdmitAsync(Source, CancellationToken.None);

        var act = () => budget.AdmitAsync(Source, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();

        (await control.AdmitAsync(Source, CancellationToken.None)).Should().NotBeNull();
        _ledger.Closures.Should().ContainSingle().Which.Outcome.Should().Be(SceneJobOutcome.Cancelled);
    }

    [UnitTest]
    public async Task AdmitAsync_NegativeSourceBytes_ThrowsArgumentOutOfRangeException()
    {
        var control = SceneJobTestSupport.CreateControl(new SceneBudgetOptions { MaxRunningJobs = 1, MaxAdmittedJobs = 1 }, _ledger);

        var act = () => control.AdmitAsync(new SceneJobSource(SceneSourceKind.Model, Bytes: -1), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [UnitTest]
    public async Task AdmitAsync_InstanceFull_RefusesUntilAJobCloses()
    {
        var control = SceneJobTestSupport.CreateControl(new SceneBudgetOptions { MaxRunningJobs = 1, MaxAdmittedJobs = 1 }, _ledger);
        var first = await control.AdmitAsync(Source, CancellationToken.None);

        var refusal = await Refusal(() => control.AdmitAsync(Source, CancellationToken.None));
        refusal.Limit.Should().Be(SceneLimit.AdmittedJobs);
        refusal.Code.Should().Be(SceneGenerationErrorCodes.CapacityExhausted);
        refusal.RetryAfterSeconds.Should().Be(5);

        await first.CloseAsync(SceneJobOutcome.Cancelled);
        await first.CloseAsync(SceneJobOutcome.Failed);
        await control.AdmitAsync(Source, CancellationToken.None);

        await Refusal(() => control.AdmitAsync(Source, CancellationToken.None));
        _ledger.Closures.Should().ContainSingle().Which.Outcome.Should().Be(SceneJobOutcome.Cancelled);
    }

    [UnitTest]
    public async Task AdmitAsync_DeploymentFull_GivesBackInstanceCapacity()
    {
        var control = SceneJobTestSupport.CreateControl(new SceneBudgetOptions { MaxRunningJobs = 1, MaxAdmittedJobs = 1 }, _ledger);
        _ledger.CapacityRefusal = new SceneLimitDiagnostic(SceneLimit.DeploymentJobs, 32, Requested: null);
        (await Refusal(() => control.AdmitAsync(Source, CancellationToken.None))).Limit.Should().Be(SceneLimit.DeploymentJobs);

        _ledger.CapacityRefusal = null;
        (await control.AdmitAsync(Source, CancellationToken.None)).Should().NotBeNull();
    }

    [UnitTest]
    public async Task AdmitAsync_LedgerUnavailable_FailsClosedAndGivesBackInstanceCapacity()
    {
        var control = SceneJobTestSupport.CreateControl(new SceneBudgetOptions { MaxRunningJobs = 1, MaxAdmittedJobs = 1 }, _ledger);
        _ledger.Failure = new ServiceUnavailableException("down");
        var act = () => control.AdmitAsync(Source, CancellationToken.None);
        await act.Should().ThrowAsync<ServiceUnavailableException>();

        _ledger.Failure = null;
        (await control.AdmitAsync(Source, CancellationToken.None)).Should().NotBeNull();
    }

    [UnitTest]
    public async Task RunAsync_PastItsDeadline_IsALimitNotACancellation()
    {
        var budget = CreateBudget(new SceneBudgetOptions { MaxJobDuration = TimeSpan.FromMilliseconds(20) });

        var refusal = await Refusal(() => budget.RunAsync(Source, WaitForeverAsync, CancellationToken.None));

        refusal.Code.Should().Be(SceneGenerationErrorCodes.DurationLimitExceeded);
        _ledger.Closures.Should().ContainSingle().Which.Outcome.Should().Be(SceneJobOutcome.LimitExceeded);
    }

    [UnitTest]
    public async Task RunAsync_CallerCancels_ClosesAsCancelledAndReclaimed()
    {
        var budget = CreateBudget();
        using var caller = new CancellationTokenSource();
        var run = budget.RunAsync(Source, WaitForeverAsync, caller.Token);
        await caller.CancelAsync();

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();

        var closure = _ledger.Closures.Should().ContainSingle().Subject;
        closure.Outcome.Should().Be(SceneJobOutcome.Cancelled);
        closure.OutputReclaimed.Should().BeTrue();
    }

    [UnitTest]
    public async Task AdmitAsync_SourceNoInstanceCanHold_IsNotRetryable()
    {
        var control = SceneJobTestSupport.CreateControl(new SceneBudgetOptions { MaxAdmittedBytes = 9 }, _ledger);

        var refusal = await Refusal(() => control.AdmitAsync(Source, CancellationToken.None));

        refusal.Limit.Should().Be(SceneLimit.AdmittedBytes);
        refusal.Code.Should().Be(SceneGenerationErrorCodes.SourceTooLarge);
        refusal.RetryAfterSeconds.Should().BeNull();
    }

    [UnitTest]
    public async Task AdmitAsync_SourceFitsOnlyOnceOthersFinish_IsRetryable()
    {
        var control = SceneJobTestSupport.CreateControl(new SceneBudgetOptions { MaxAdmittedBytes = 15 }, _ledger);
        await control.AdmitAsync(Source, CancellationToken.None);

        var refusal = await Refusal(() => control.AdmitAsync(Source, CancellationToken.None));

        refusal.Limit.Should().Be(SceneLimit.AdmittedBytes);
        refusal.Code.Should().Be(SceneGenerationErrorCodes.CapacityExhausted);
        refusal.RetryAfterSeconds.Should().NotBeNull();
    }

    [UnitTest]
    public async Task RenewAdmittedAsync_PreparedSourceCanNeverFit_IsNotRetryableAndClosesAsALimit()
    {
        var budget = CreateBudget(new SceneBudgetOptions { MaxAdmittedBytes = 50 });
        await budget.AdmitAsync(Source, CancellationToken.None);

        var refusal = await Refusal(() => budget.RunAsync(
            new SceneJobSource(SceneSourceKind.PointCloud, Bytes: 51), (_, _) => Task.FromResult(true), CancellationToken.None));

        refusal.Code.Should().Be(SceneGenerationErrorCodes.SourceTooLarge);
        _ledger.Closures.Should().ContainSingle().Which.Outcome.Should().Be(SceneJobOutcome.LimitExceeded);
    }

    [UnitTest]
    public async Task PrepareAsync_PastItsDeadline_IsALimitAndLaterCallsShareTheAllowance()
    {
        var budget = CreateBudget(new SceneBudgetOptions { MaxPreparationDuration = TimeSpan.FromMilliseconds(20) });
        await budget.AdmitAsync(Source, CancellationToken.None);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var refusal = await Refusal(() => budget.PrepareAsync(PrepareForeverAsync, CancellationToken.None));
            refusal.Limit.Should().Be(SceneLimit.PreparationDuration);
            refusal.Code.Should().Be(SceneGenerationErrorCodes.DurationLimitExceeded);
        }
    }

    [UnitTest]
    public async Task PrepareAsync_CallerCancels_StaysACancellation()
    {
        var budget = CreateBudget();
        await budget.AdmitAsync(Source, CancellationToken.None);

        var act = () => budget.PrepareAsync(PrepareForeverAsync, new CancellationToken(canceled: true));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    public async Task EnsureOutputFits_OneFileTooMany_IsAnOutputLimit()
    {
        var job = await SceneJobTestSupport.AdmitAsync(new SceneBudgetOptions { MaxOutputObjects = 2 }, _ledger);

        job.EnsureOutputFits(new SceneOutputSize(Bytes: 1, Objects: 2));
        var refusal = await Refusal(() =>
        {
            job.EnsureOutputFits(new SceneOutputSize(Bytes: 1, Objects: 3));
            return Task.CompletedTask;
        });

        refusal.Limit.Should().Be(SceneLimit.OutputObjects);
        refusal.Code.Should().Be(SceneGenerationErrorCodes.OutputLimitExceeded);
        refusal.Requested.Should().Be(3);
    }

    [UnitTest]
    public void ToLedgerLimits_LeaseOutlivesTheLongestPhase()
    {
        var budgets = new SceneBudgetOptions
        {
            MaxPreparationDuration = TimeSpan.FromHours(2),
            MaxJobDuration = TimeSpan.FromHours(1),
        };

        budgets.ToLedgerLimits().JobLease.Should().BeGreaterThan(TimeSpan.FromHours(2));
    }

    [UnitTest]
    public async Task WaitForSlotAsync_QueuedPastTheRenewalInterval_RenewsTheLedgerLease()
    {
        var lease = await SceneJobTestSupport.AdmitAsync(ledger: _ledger);
        using var slots = new SemaphoreSlim(0, 1);
        var waiting = lease.WaitForSlotAsync(slots, TimeSpan.FromMilliseconds(10), CancellationToken.None);

        while (_ledger.Reservations.Count < 3)
        {
            await Task.Delay(5);
        }

        slots.Release();
        await waiting;
        _ledger.Reservations.Select(reservation => reservation.JobId).Distinct().Should().ContainSingle();
        lease.QueueRenewalInterval.Should().Be(new SceneBudgetOptions().ToLedgerLimits().JobLease / 2);
    }

    [UnitTest]
    public async Task WaitForSlotAsync_RenewalRefused_StopsWaitingWithTheLimit()
    {
        var lease = await SceneJobTestSupport.AdmitAsync(ledger: _ledger);
        _ledger.CapacityRefusal = new SceneLimitDiagnostic(SceneLimit.DeploymentJobs, Maximum: 1, Requested: null);
        using var slots = new SemaphoreSlim(0, 1);

        var refusal = await Refusal(() => lease.WaitForSlotAsync(slots, TimeSpan.FromMilliseconds(1), CancellationToken.None));

        refusal.Limit.Should().Be(SceneLimit.DeploymentJobs);
    }

    [UnitTest]
    public void IsValid_InconsistentLimits_IsFalse()
    {
        new SceneBudgetOptions().IsValid().Should().BeTrue();
        new SceneBudgetOptions { MaxRunningJobs = 9 }.IsValid().Should().BeFalse();
        new SceneBudgetOptions { MaxStoredBytes = 0 }.IsValid().Should().BeFalse();
        new SceneBudgetOptions { MaxJobDuration = TimeSpan.FromDays(2) }.IsValid().Should().BeFalse();
        new SceneBudgetOptions { MaxPreparationDuration = TimeSpan.Zero }.IsValid().Should().BeFalse();
    }

    [UnitTest]
    public async Task Metrics_EveryLabelValue_ComesFromAClosedEnum()
    {
        var allowed = BuildAllowedMetricLabels();
        using var measurements = new SceneMeasurements();

        var budget = CreateBudget(new SceneBudgetOptions { MaxPointCount = 5 });
        await budget.RunAsync(
            Source,
            async (job, token) =>
            {
                await job.ReserveOutputAsync(
                    new SceneOutputSize(7, 2), new SceneAssetDestination("/secret/scene", "secret"), token);
                return true;
            },
            CancellationToken.None);
        await Refusal(() => budget.RunAsync<bool>(
            Source,
            (job, _) =>
            {
                job.EnsurePointCount(6);
                return Task.FromResult(true);
            },
            CancellationToken.None));

        await CreateSampler().SampleAsync(CancellationToken.None);
        measurements.RecordObservableInstruments();

        measurements.Instruments.Should().Contain(
        [
            "honua_scene_limit_rejections_total", "honua_scene_jobs_finished_total", "honua_scene_job_duration_ms",
            "honua_scene_job_staged_bytes", "honua_scene_source_bytes_total", "honua_scene_published_bytes_total",
            "honua_scene_published_objects_total", "honua_scene_stored_bytes", "honua_scene_stored_scenes",
        ]);
        measurements.Labels.Should().OnlyContain(value => value is string && allowed.Contains((string)value));
    }

    [UnitTest]
    public async Task SampleAsync_LedgerFails_RemovesTheStoredSceneSeries()
    {
        var observed = new Dictionary<string, long>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, self) =>
        {
            if (instrument.Meter == HonuaTelemetry.Meter && instrument.Name == "honua_scene_stored_bytes")
            {
                self.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => observed[(string)tags[0].Value!] = value);
        listener.Start();
        _ledger.Usage = new SceneUsage { Active = new SceneUsageTotal(2, 70), Abandoned = new SceneUsageTotal(1, 5) };

        await CreateSampler().SampleAsync(CancellationToken.None);
        listener.RecordObservableInstruments();
        observed["active"].Should().Be(70);
        observed["abandoned"].Should().Be(5);

        observed.Clear();
        _ledger.Failure = new ServiceUnavailableException("down");
        await CreateSampler().SampleAsync(CancellationToken.None);
        listener.RecordObservableInstruments();
        observed.Should().BeEmpty();
    }

    private static HashSet<string> BuildAllowedMetricLabels()
        => Enum.GetValues<SceneSourceKind>().Select(kind => kind.ToWireValue())
            .Concat(Enum.GetValues<SceneJobOutcome>().Select(outcome => outcome.ToWireValue()))
            .Concat(Enum.GetValues<SceneLimit>().Select(limit => limit.ToWireValue()))
            .Concat(Enum.GetValues<SceneValidationOutcome>().Select(SceneJobMetrics.ToWireValue))
            .Concat(Enum.GetValues<SceneOriginKind>().Select(SceneDeliveryMetrics.ToWireValue))
            .Concat(Enum.GetValues<SceneOriginOperation>().Select(SceneDeliveryMetrics.ToWireValue))
            .Concat(Enum.GetValues<SceneOriginOutcome>().Select(SceneDeliveryMetrics.ToWireValue))
            .Concat(Enum.GetValues<SceneDeliverySurface>().Select(SceneDeliveryMetrics.ToWireValue))
            .Concat(Enum.GetValues<SceneAccessTier>().Select(SceneDeliveryMetrics.ToWireValue))
            .Concat(Enum.GetValues<SceneCacheSurface>().Select(SceneDeliveryMetrics.ToWireValue))
            .Concat(Enum.GetValues<SceneCacheOutcome>().Select(SceneDeliveryMetrics.ToWireValue))
            .Concat(["active", "superseded", "abandoned", "in_flight"])
            .ToHashSet(StringComparer.Ordinal);

    private SceneUsageSampler CreateSampler()
        => new(_ledger, TimeProvider.System, NullLogger<SceneUsageSampler>.Instance);

    private SceneJobBudget CreateBudget(SceneBudgetOptions? budgets = null)
        => new(SceneJobTestSupport.CreateControl(budgets, _ledger));

    private static async Task<bool> PrepareForeverAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return true;
    }

    private static async Task<bool> WaitForeverAsync(SceneJobLease job, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return true;
    }

    private static async Task<SceneLimitDiagnostic> Refusal(Func<Task> act)
        => (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;

    // Records every scene instrument the shared meter publishes, with each label value it is measured with.
    private sealed class SceneMeasurements : IDisposable
    {
        private readonly MeterListener _listener = new();

        public SceneMeasurements()
        {
            _listener.InstrumentPublished = (instrument, self) =>
            {
                if (instrument.Meter == HonuaTelemetry.Meter && instrument.Name.StartsWith("honua_scene_", StringComparison.Ordinal))
                {
                    self.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Capture(instrument, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Capture(instrument, tags));
            _listener.Start();
        }

        public HashSet<string> Instruments { get; } = new(StringComparer.Ordinal);

        public List<object?> Labels { get; } = [];

        public void RecordObservableInstruments() => _listener.RecordObservableInstruments();

        public void Dispose() => _listener.Dispose();

        private void Capture(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            lock (Labels)
            {
                Instruments.Add(instrument.Name);
                foreach (var tag in tags)
                {
                    Labels.Add(tag.Value);
                }
            }
        }
    }
}

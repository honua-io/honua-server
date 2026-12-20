// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;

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
    public void IsValid_InconsistentLimits_IsFalse()
    {
        new SceneBudgetOptions().IsValid().Should().BeTrue();
        new SceneBudgetOptions { MaxRunningJobs = 9 }.IsValid().Should().BeFalse();
        new SceneBudgetOptions { MaxStoredBytes = 0 }.IsValid().Should().BeFalse();
        new SceneBudgetOptions { MaxJobDuration = TimeSpan.FromDays(2) }.IsValid().Should().BeFalse();
    }

    [UnitTest]
    public async Task Metrics_EveryLabelValue_ComesFromAClosedEnum()
    {
        var allowed = Enum.GetValues<SceneSourceKind>().Select(kind => kind.ToWireValue())
            .Concat(Enum.GetValues<SceneJobOutcome>().Select(outcome => outcome.ToWireValue()))
            .Concat(Enum.GetValues<SceneLimit>().Select(limit => limit.ToWireValue()))
            .ToHashSet(StringComparer.Ordinal);
        var instruments = new HashSet<string>(StringComparer.Ordinal);
        var labels = new List<object?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, self) =>
        {
            if (instrument.Meter == HonuaTelemetry.Meter && instrument.Name.StartsWith("honua_scene_", StringComparison.Ordinal))
            {
                self.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Capture(instrument, tags));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Capture(instrument, tags));
        listener.Start();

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

        instruments.Should().Contain(
        [
            "honua_scene_limit_rejections_total", "honua_scene_jobs_finished_total", "honua_scene_job_duration_ms",
            "honua_scene_job_staged_bytes", "honua_scene_source_bytes_total", "honua_scene_published_bytes_total",
            "honua_scene_published_objects_total",
        ]);
        labels.Should().OnlyContain(value => value is string && allowed.Contains((string)value));

        void Capture(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            lock (labels)
            {
                instruments.Add(instrument.Name);
                foreach (var tag in tags)
                {
                    labels.Add(tag.Value);
                }
            }
        }
    }

    private SceneJobBudget CreateBudget(SceneBudgetOptions? budgets = null)
        => new(SceneJobTestSupport.CreateControl(budgets, _ledger));

    private static async Task<bool> WaitForeverAsync(SceneJobLease job, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return true;
    }

    private static async Task<SceneLimitDiagnostic> Refusal(Func<Task> act)
        => (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
}

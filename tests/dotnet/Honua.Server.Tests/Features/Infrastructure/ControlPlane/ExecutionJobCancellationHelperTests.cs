// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.ControlPlane;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Collection("ControlPlaneTransitionTelemetry")]
public sealed class ExecutionJobCancellationHelperTests
{
    private const string TransitionTestBackendNoOp = "execution-cancel-noop-test";
    private const string TransitionTestBackendCancelled = "execution-cancel-terminal-test";

    [UnitTest]
    public async Task QueuedAttemptedImportCancellation_PreservesReceiptRecovery()
    {
        var job = CreateJobRecord("import-recovery", ExecutionJobStatus.Queued, backend: "local");
        job = job with { AttemptCount = 1, Spec = job.Spec with { Kind = ExecutionJobKind.GeoservicesImport } };
        var store = Substitute.For<IExecutionJobStore>();
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(true);

        var result = await ExecutionJobCancellationHelper.TryApplyAsync(store, job.OperationId, job, "Cancelled");

        result.State.Should().Be(ExecutionJobCancellationState.CancellationRequested);
        result.Job!.Status.Should().Be(ExecutionJobStatus.Queued);
        result.Job.CancellationRequestedAt.Should().NotBeNull();
        result.TerminalTransition.Should().BeNull();
    }

    [UnitTest]
    public async Task UnclaimedRasterJobCancellation_SettlesTheSubmittedRasterSummary()
    {
        var job = CreateJobRecord("raster-cancel", ExecutionJobStatus.Running) with
        {
            RasterExecutionJson = ExecutionJobReconcilerTests.CreateSubmittedServerRasterSummaryJson(),
        };
        var store = new RecordingJobStore(job);

        await ExecutionJobCancellationHelper.TryApplyAsync(store, job.OperationId, job, "Cancelled by operator");

        var persisted = (await store.GetAsync(job.OperationId))!;
        persisted.Status.Should().Be(ExecutionJobStatus.Cancelled);
        ExecutionJobReconcilerTests.AssertSettledSummary(persisted, RasterTelemetryOutcome.Cancelled);
    }

    [UnitTest]
    public async Task QueuedLocalCancellationCasLosesToManualRetry_DoesNotCancelSuccessor()
    {
        var original = CreateJobRecord("queued-retry", ExecutionJobStatus.Queued, backend: "local") with { Version = 1 };
        // A queued job can be cancelled and manually retried without changing claim or attempt fields.
        var successor = original with { Version = 3, ManualRetryGeneration = 1, CurrentPhase = "Queued for manual retry" };
        var store = Substitute.For<IExecutionJobStore>();
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false, true);
        store.GetAsync(original.OperationId, Arg.Any<CancellationToken>()).Returns(successor);

        var result = await ExecutionJobCancellationHelper.TryApplyAsync(store, original.OperationId, original, "Cancelled");

        result.State.Should().Be(ExecutionJobCancellationState.Unconfirmed);
        await store.Received(1).TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(1, 3)]
    [InlineData(1, 5)]
    public async Task QueuedCancellationCasLosesToWorkerPickup_RequestsDurableCancellation(int attemptIncrement, long version)
    {
        var original = CreateJobRecord("queued-pickup", ExecutionJobStatus.Queued, backend: "local") with { Version = 1 };
        var claimed = original with
        {
            Version = version,
            Status = ExecutionJobStatus.Running,
            AttemptCount = original.AttemptCount + attemptIncrement,
            ClaimedBy = "worker",
            ClaimedAt = DateTimeOffset.UtcNow
        };
        await AssertWorkerPickupCancellationAsync(original, claimed);
    }

    [UnitTheory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task QueuedRetryCancellationCasLosesToWorkerPickup_RequestsDurableCancellation(long version)
    {
        var original = CreateJobRecord("queued-retry-pickup", ExecutionJobStatus.Queued, backend: "local") with
        {
            Version = 1,
            AttemptCount = 1,
            NextRetryAt = DateTimeOffset.UtcNow.AddSeconds(-1)
        };
        var claimed = original with
        {
            Version = version,
            Status = ExecutionJobStatus.Running,
            AttemptCount = original.AttemptCount + 1,
            ClaimedBy = "worker",
            ClaimedAt = DateTimeOffset.UtcNow,
            NextRetryAt = null
        };
        await AssertWorkerPickupCancellationAsync(original, claimed);
    }

    private static async Task AssertWorkerPickupCancellationAsync(ExecutionJobRecord original, ExecutionJobRecord claimed)
    {
        var store = Substitute.For<IExecutionJobStore>();
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false, true);
        store.GetAsync(original.OperationId, Arg.Any<CancellationToken>()).Returns(claimed);

        var result = await ExecutionJobCancellationHelper.TryApplyAsync(store, original.OperationId, original, "Cancelled");

        result.State.Should().Be(ExecutionJobCancellationState.CancellationRequested);
        result.Job!.CancellationRequestedAt.Should().NotBeNull();
        await store.Received(1).TrySetAsync(Arg.Is<ExecutionJobRecord>(job =>
            job.ClaimedBy == "worker" && job.CancellationRequestedAt.HasValue),
            Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData("local")]
    [InlineData("remote")]
    public async Task CancellationCasLosesToRetry_DoesNotModifySuccessor(string backend)
    {
        var original = CreateJobRecord("cancel-retry", ExecutionJobStatus.Running) with
        { AttemptCount = 1, ClaimedBy = "worker", ClaimedAt = DateTimeOffset.UtcNow };
        var successor = original with
        {
            Status = ExecutionJobStatus.Queued,
            Version = original.Version + 1,
            ClaimedBy = null,
            ClaimedAt = null,
            NextRetryAt = DateTimeOffset.UtcNow
        };
        var store = Substitute.For<IExecutionJobStore>();
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false, true);
        store.GetAsync(original.OperationId, Arg.Any<CancellationToken>()).Returns(successor);

        if (backend == "remote")
        {
            var result = await ExecutionJobCancellationHelper.TryStampRemoteCancelRequestedAtAsync(store, original);
            result.Outcome.Should().Be(RemoteCancelStampOutcome.Unconfirmed);
        }
        else
        {
            var result = await ExecutionJobCancellationHelper.TryApplyAsync(store, original.OperationId, original, "Cancelled");
            result.State.Should().Be(ExecutionJobCancellationState.Unconfirmed);
        }

        await store.Received(1).TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task TryApplyBackendCancelAsync_RetryWinsBeforeReread_DoesNotCancelRetry()
    {
        var cancelledAttempt = CreateJobRecord("delayed-cancel", ExecutionJobStatus.Running) with
        {
            AttemptCount = 1,
            CancellationRequestedAt = DateTimeOffset.UtcNow,
            ProviderOperationId = "old-provider"
        };
        // Console retry preserves AttemptCount until pickup, but clears the cancellation and provider.
        var retried = cancelledAttempt with
        {
            Status = ExecutionJobStatus.Queued,
            Version = 2,
            CancellationRequestedAt = null,
            ProviderOperationId = null,
            NextRetryAt = DateTimeOffset.UtcNow
        };
        var store = Substitute.For<IExecutionJobStore>();
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false, true);
        store.GetAsync(retried.OperationId, Arg.Any<CancellationToken>()).Returns(retried);

        var result = await ExecutionJobCancellationHelper.TryApplyBackendCancelAsync(store, (cancelledAttempt, new BatchComputeObservation { Status = ExecutionJobStatus.Cancelled }));

        result.Outcome.Should().Be(BackendCancelApplyOutcome.Unconfirmed);
        result.TerminalTransition.Should().BeNull();
        await store.Received(1).TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TryApplyBackendCancelAsync_IdenticalNonterminalObservation_IsNoOpAndDoesNotBumpUpdatedAt()
    {
        // Invariant: repeated remote cancel polls that observe the same nonterminal state
        // must not refresh UpdatedAt. If they did, the reconciler's missing-registration
        // grace window would never expire and orphaned jobs would stall forever.
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-30);
        var updatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var cancellationRequestedAt = DateTimeOffset.UtcNow.AddMinutes(-9);
        var job = CreateJobRecord("job-noop", ExecutionJobStatus.Running, backend: TransitionTestBackendNoOp) with
        {
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
            ClaimedBy = "worker-1",
            ClaimedAt = createdAt.AddMinutes(1),
            CancellationRequestedAt = cancellationRequestedAt,
            ProviderOperationId = "provider-op-1",
            PercentComplete = 42d,
            CurrentPhase = "Running"
        };
        var jobStore = new RecordingJobStore(job);

        var observation = new BatchComputeObservation
        {
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = "provider-op-1",
            PercentComplete = 42d,
            Message = "Running"
        };

        var transitions = ListenForTransitions(TransitionTestBackendNoOp);
        using var listener = transitions.Listener;

        var result = await ExecutionJobCancellationHelper.TryApplyBackendCancelAsync(jobStore, (job, observation));

        result.Outcome.Should().Be(BackendCancelApplyOutcome.Applied);
        result.Job.Should().BeSameAs(job,
            "identical nonterminal observations must preserve the original record reference");
        jobStore.TrySetInvocations.Should().Be(0,
            "no-op observations must not touch the durable store â€” otherwise UpdatedAt gets refreshed");

        var stored = await jobStore.GetAsync("job-noop");
        stored!.UpdatedAt.Should().Be(updatedAt,
            "the durable UpdatedAt must not advance for idempotent cancel observations");
        stored.CancellationRequestedAt.Should().Be(cancellationRequestedAt);

        transitions.Events.Should().BeEmpty(
            "no status change occurred, so no transition metric should be emitted");
    }

    [Fact]
    public async Task TryApplyBackendCancelAsync_FirstNonterminalObservation_SetsCancellationRequestedAt()
    {
        // Initial idempotent remote cancel still needs to persist CancellationRequestedAt
        // so workers can observe the durable signal via heartbeat. This is the single
        // allowed UpdatedAt bump for the idempotent nonterminal path.
        var updatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var job = CreateJobRecord("job-first", ExecutionJobStatus.Running) with
        {
            UpdatedAt = updatedAt,
            ClaimedBy = "worker-2",
            CancellationRequestedAt = null,
            PercentComplete = 12d,
            CurrentPhase = "Running"
        };
        var jobStore = new RecordingJobStore(job);

        var observation = new BatchComputeObservation
        {
            Status = ExecutionJobStatus.Running,
            PercentComplete = 12d,
            Message = "Running"
        };

        var result = await ExecutionJobCancellationHelper.TryApplyBackendCancelAsync(jobStore, (job, observation));

        result.Outcome.Should().Be(BackendCancelApplyOutcome.Applied);
        result.Job.Should().NotBeSameAs(job);
        result.Job!.CancellationRequestedAt.Should().NotBeNull(
            "the initial observation writes the durable cancellation signal");
        result.Job.UpdatedAt.Should().BeAfter(updatedAt,
            "writing the cancellation signal is a real state change and must bump UpdatedAt");
        jobStore.TrySetInvocations.Should().Be(1);
    }

    [Fact]
    public async Task TryApplyBackendCancelAsync_TerminalCancelledObservation_PersistsAndEmitsTransitionMetric()
    {
        var job = CreateJobRecord("job-terminal", ExecutionJobStatus.Running, backend: TransitionTestBackendCancelled) with
        {
            ClaimedBy = "worker-3",
            CancellationRequestedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        var jobStore = new RecordingJobStore(job);

        var observation = new BatchComputeObservation
        {
            Status = ExecutionJobStatus.Cancelled,
            Message = "Cancelled by user"
        };

        var transitions = ListenForTransitions(TransitionTestBackendCancelled);
        using var listener = transitions.Listener;

        var result = await ExecutionJobCancellationHelper.TryApplyBackendCancelAsync(jobStore, (job, observation));

        result.Outcome.Should().Be(BackendCancelApplyOutcome.Applied);
        result.Job!.Status.Should().Be(ExecutionJobStatus.Cancelled);
        result.Job.CompletedAt.Should().NotBeNull(
            "terminal observations must stamp CompletedAt");
        result.Job.CurrentPhase.Should().Be("Cancelled by user");
        jobStore.TrySetInvocations.Should().Be(1);

        transitions.Events.Should().ContainSingle(t =>
            t.PreviousStatus == nameof(ExecutionJobStatus.Running)
            && t.Status == nameof(ExecutionJobStatus.Cancelled),
            "Running -> Cancelled is a real transition and must emit the counter");
    }

    [Fact]
    public async Task TryApplyBackendCancelAsync_TerminalConflict_ReturnsConflictWithFreshRecord()
    {
        // When the backend reports terminal Failed while we're trying to cancel, the
        // caller needs the fresh terminal state so it can report the conflict rather
        // than overwriting the finalized record.
        var job = CreateJobRecord("job-conflict", ExecutionJobStatus.Running) with
        {
            ClaimedBy = "worker-4"
        };
        var conflictingJob = job with
        {
            Status = ExecutionJobStatus.Failed,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "worker crashed"
        };
        var jobStore = new RecordingJobStore(conflictingJob) { RejectAllTrySet = true };

        var observation = new BatchComputeObservation
        {
            Status = ExecutionJobStatus.Cancelled,
            Message = "Cancelled by user"
        };

        var result = await ExecutionJobCancellationHelper.TryApplyBackendCancelAsync(jobStore, (job, observation));

        result.Outcome.Should().Be(BackendCancelApplyOutcome.TerminalConflict);
        result.TerminalStatus.Should().Be(ExecutionJobStatus.Failed);
        result.Job!.ErrorMessage.Should().Be("worker crashed");
    }

    [Fact]
    public async Task TryApplyBackendCancelAsync_MissingJob_ReturnsMissingOutcome()
    {
        var job = CreateJobRecord("job-missing", ExecutionJobStatus.Running);
        var jobStore = new RecordingJobStore() { RejectAllTrySet = true };

        var observation = new BatchComputeObservation
        {
            Status = ExecutionJobStatus.Cancelled,
            Message = "Cancelled"
        };

        var result = await ExecutionJobCancellationHelper.TryApplyBackendCancelAsync(jobStore, (job, observation));

        result.Outcome.Should().Be(BackendCancelApplyOutcome.Missing);
        result.Job.Should().BeNull();
    }

    [Fact]
    public async Task TryStampRemoteCancelRequestedAtAsync_UnstampedNonterminalRecord_StampsAndBumpsUpdatedAt()
    {
        // First remote cancel attempt on an in-flight job must durably stamp
        // CancellationRequestedAt before the backend is called so that a racing
        // repeat caller observing NotFound on the provider side routes to
        // BuildObservationForMissingJob's cancellation-intent branch (Cancelled)
        // rather than Failed.
        var updatedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var job = CreateJobRecord("job-stamp", ExecutionJobStatus.Running) with
        {
            UpdatedAt = updatedAt,
            ClaimedBy = "worker-stamp",
            CancellationRequestedAt = null
        };
        var jobStore = new RecordingJobStore(job);

        var result = await ExecutionJobCancellationHelper.TryStampRemoteCancelRequestedAtAsync(
            jobStore, job);

        result.Outcome.Should().Be(RemoteCancelStampOutcome.Stamped);
        result.Job!.CancellationRequestedAt.Should().NotBeNull();
        result.Job.UpdatedAt.Should().BeAfter(updatedAt);
        result.Job.Status.Should().Be(ExecutionJobStatus.Running,
            "stamping records cancellation intent without terminalizing the record");
        jobStore.TrySetInvocations.Should().Be(1);
    }

    [Fact]
    public async Task TryStampRemoteCancelRequestedAtAsync_AlreadyStamped_ReturnsAlreadyStampedWithoutWrite()
    {
        // Idempotent: a repeat remote cancel on a record that already has
        // CancellationRequestedAt set must not refresh UpdatedAt â€” the reconciler's
        // missing-registration grace window relies on an unchanged UpdatedAt for
        // repeated idempotent cancel observations.
        var updatedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var stampedAt = updatedAt;
        var job = CreateJobRecord("job-already-stamped", ExecutionJobStatus.Running) with
        {
            UpdatedAt = updatedAt,
            ClaimedBy = "worker-already",
            CancellationRequestedAt = stampedAt
        };
        var jobStore = new RecordingJobStore(job);

        var result = await ExecutionJobCancellationHelper.TryStampRemoteCancelRequestedAtAsync(
            jobStore, job);

        result.Outcome.Should().Be(RemoteCancelStampOutcome.AlreadyStamped);
        result.Job.Should().BeSameAs(job,
            "already-stamped records must return the same reference to avoid bumping UpdatedAt");
        jobStore.TrySetInvocations.Should().Be(0);
    }

    [Fact]
    public async Task TryStampRemoteCancelRequestedAtAsync_TerminalRecord_ReturnsTerminalConflict()
    {
        var job = CreateJobRecord("job-terminal-stamp", ExecutionJobStatus.Succeeded) with
        {
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        var jobStore = new RecordingJobStore(job);

        var result = await ExecutionJobCancellationHelper.TryStampRemoteCancelRequestedAtAsync(
            jobStore, job);

        result.Outcome.Should().Be(RemoteCancelStampOutcome.TerminalConflict);
        result.TerminalStatus.Should().Be(ExecutionJobStatus.Succeeded);
        jobStore.TrySetInvocations.Should().Be(0);
    }

    [Fact]
    public async Task TryStampRemoteCancelRequestedAtAsync_CasLosesToConcurrentTerminal_ReturnsTerminalConflict()
    {
        // CAS race: between the caller's Get and this stamp the provider already
        // transitioned the record to Failed (for example, the worker crashed). The
        // stamp must surface the terminal state so the caller reports a conflict
        // instead of silently overwriting the finalized record.
        var stale = CreateJobRecord("job-race-terminal", ExecutionJobStatus.Running);
        var fresh = stale with
        {
            Status = ExecutionJobStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "worker died"
        };
        var jobStore = new RecordingJobStore(fresh) { RejectAllTrySet = true };

        var result = await ExecutionJobCancellationHelper.TryStampRemoteCancelRequestedAtAsync(
            jobStore, stale);

        result.Outcome.Should().Be(RemoteCancelStampOutcome.TerminalConflict);
        result.TerminalStatus.Should().Be(ExecutionJobStatus.Failed);
        result.Job!.ErrorMessage.Should().Be("worker died");
    }

    [Fact]
    public async Task TryStampRemoteCancelRequestedAtAsync_MissingRecord_ReturnsMissing()
    {
        var job = CreateJobRecord("job-missing-stamp", ExecutionJobStatus.Running);
        var jobStore = new RecordingJobStore() { RejectAllTrySet = true };

        var result = await ExecutionJobCancellationHelper.TryStampRemoteCancelRequestedAtAsync(
            jobStore, job);

        result.Outcome.Should().Be(RemoteCancelStampOutcome.Missing);
        result.Job.Should().BeNull();
    }

    [Fact]
    public async Task TryStampRemoteCancelRequestedAtAsync_CasLosesToConcurrentStamper_ReturnsAlreadyStamped()
    {
        // The exact race the stamp protects against: a concurrent caller stamps
        // CancellationRequestedAt first. The losing CAS must re-read, see the stamp,
        // and fall through as AlreadyStamped â€” not retry-and-overwrite. This is what
        // makes the downstream backend.CancelAsync see CancellationRequestedAt set
        // and map NotFound -> Cancelled instead of Failed.
        var stale = CreateJobRecord("job-race-stamped", ExecutionJobStatus.Running);
        var concurrentlyStamped = stale with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow.AddMilliseconds(-1),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var jobStore = new RecordingJobStore(concurrentlyStamped) { RejectAllTrySet = true };

        var result = await ExecutionJobCancellationHelper.TryStampRemoteCancelRequestedAtAsync(
            jobStore, stale);

        result.Outcome.Should().Be(RemoteCancelStampOutcome.AlreadyStamped);
        result.Job!.CancellationRequestedAt.Should().Be(concurrentlyStamped.CancellationRequestedAt);
        result.Job.Status.Should().Be(ExecutionJobStatus.Running,
            "the losing caller must not terminalize the record â€” only surface the durable intent");
    }

    [Fact]
    public void MergeBackendCancelObservation_IdenticalObservation_ReturnsOriginalRecordReference()
    {
        var now = DateTimeOffset.UtcNow;
        var job = CreateJobRecord("job-merge", ExecutionJobStatus.Running) with
        {
            ProviderOperationId = "provider-abc",
            PercentComplete = 75d,
            CurrentPhase = "Running",
            CancellationRequestedAt = now.AddMinutes(-1)
        };

        var observation = new BatchComputeObservation
        {
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = "provider-abc",
            PercentComplete = 75d,
            Message = "Running"
        };

        var merged = ExecutionJobCancellationHelper.MergeBackendCancelObservation(job, observation, now);

        merged.Should().BeSameAs(job,
            "the merge must return the same reference when all observable fields match â€” callers rely on ReferenceEquals to detect no-ops");
    }

    private static (MeterListener Listener, List<(string? Status, string? PreviousStatus)> Events) ListenForTransitions(string expectedBackend)
    {
        var events = new List<(string? Status, string? PreviousStatus)>();
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == HonuaTelemetry.ServiceName
                    && instrument.Name == ControlPlaneTelemetry.Metrics.ExecutionJobTransitions)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            string? backend = null;
            string? status = null;
            string? previous = null;
            foreach (var tag in tags)
            {
                if (tag.Key == ControlPlaneTelemetry.Tags.Backend)
                {
                    backend = tag.Value as string;
                }
                else if (tag.Key == "honua.controlplane.execution.status")
                {
                    status = tag.Value as string;
                }
                else if (tag.Key == "honua.controlplane.execution.previous_status")
                {
                    previous = tag.Value as string;
                }
            }

            if (!string.Equals(backend, expectedBackend, StringComparison.Ordinal))
            {
                return;
            }

            lock (events)
            {
                events.Add((status, previous));
            }
        });
        listener.Start();
        return (listener, events);
    }

    private static ExecutionJobRecord CreateJobRecord(
        string operationId,
        ExecutionJobStatus status,
        string backend = "azure-batch") => new()
        {
            OperationId = operationId,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-15),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AzureBatch,
                Backend = backend,
                WorkloadId = "plan-cancel",
                WorkloadName = "Geoprocessing"
            }
        };

    private sealed class RecordingJobStore : IExecutionJobStore
    {
        private readonly Dictionary<string, ExecutionJobRecord> _jobs;

        public RecordingJobStore(params ExecutionJobRecord[] jobs)
        {
            _jobs = jobs.ToDictionary(job => job.OperationId, StringComparer.Ordinal);
        }

        public bool RejectAllTrySet { get; init; }

        public int TrySetInvocations { get; private set; }

        public Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> TryCreateAsync(ExecutionJobRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<ExecutionJobRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(_jobs.TryGetValue(operationId, out var job) ? job : null);

        public Task SetAsync(ExecutionJobRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _jobs[operation.OperationId] = operation;
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(ExecutionJobRecord job, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            TrySetInvocations++;
            if (RejectAllTrySet)
            {
                return Task.FromResult(false);
            }

            _jobs[job.OperationId] = job;
            return Task.FromResult(true);
        }

        public Task<ExecutionJobPage> QueryAsync(ExecutionJobQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(new ExecutionJobPage
            {
                Items = _jobs.Values
                    .OrderByDescending(job => job.CreatedAt)
                    .Take(query.Limit)
                    .ToArray()
            });

        public Task<IReadOnlyList<ExecutionJobRecord>> ListActiveAsync(ExecutionJobKind? kind = null, int? limit = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ExecutionJobRecord>>(_jobs.Values.ToArray());
    }
}

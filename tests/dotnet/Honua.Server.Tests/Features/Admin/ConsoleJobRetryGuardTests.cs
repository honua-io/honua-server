// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Geoprocessing.CustomCode;
using Honua.Infrastructure.Authentication;
using Honua.Migration;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Jobs;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ConsoleJobRetryGuardTests
{
    [UnitTest]
    public async Task RetryAsync_CustomCodeGuardAllows_PreservesRetainedArtifactReferences()
    {
        var receipt = Receipt(0, 1024);
        var job = CustomCodeJob([receipt, "data:text/plain;base64,aGk="]);
        ExecutionJobRecord? saved = null;
        var store = CreateJobStore(job, updated => saved = updated);
        var queue = Substitute.For<IJobQueue>();
        using var services = BuildServices(store, queue, [new CustomCodeArtifactRetryGuard()]);
        var console = CreateConsole(services);

        var response = await console.RetryAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        response.Should().NotBeNull();
        saved.Should().NotBeNull();
        saved!.Status.Should().Be(ExecutionJobStatus.Queued);
        saved.ArtifactReferences.Should().Equal([receipt]);
    }

    [UnitTest]
    public async Task RetryAsync_CustomCodeGuardRefuses_ThrowsConflictAndDoesNotRequeue()
    {
        var exhaustedReceipts = new[]
        {
            Receipt(0, 64L << 20),
            Receipt(1, 64L << 20),
            Receipt(2, 64L << 20),
            Receipt(3, (63L << 20) + 1),
        };
        var job = CustomCodeJob(exhaustedReceipts);
        var store = CreateJobStore(job, _ => { });
        var queue = Substitute.For<IJobQueue>();
        using var services = BuildServices(store, queue, [new CustomCodeArtifactRetryGuard()]);
        var console = CreateConsole(services);

        var act = async () => await console.RetryAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        await act.Should().ThrowAsync<ConsoleJobConflictException>()
            .WithMessage("*cumulative artifact capacity*");
        await store.DidNotReceiveWithAnyArgs().TrySetAsync(default!, default, default);
        await queue.DidNotReceiveWithAnyArgs().RequeueAsync(default!, default, default, default);
    }

    [UnitTest]
    public async Task GetActionsAsync_CustomCodeGuardRefuses_DisablesRetryActionWithRefusalReason()
    {
        var invalidReceipt = Receipt(0, 1).Replace("custom-job-1", "other-job", StringComparison.Ordinal);
        var job = CustomCodeJob([invalidReceipt]);
        var store = CreateJobStore(job, _ => { });
        var queue = Substitute.For<IJobQueue>();
        using var services = BuildServices(store, queue, [new CustomCodeArtifactRetryGuard()]);
        var console = CreateConsole(services);

        var actions = await console.GetActionsAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        actions.Should().NotBeNull();
        var retry = actions!.Actions.Single(action => action.Name == "retry");
        retry.Allowed.Should().BeFalse();
        retry.DisabledReason.Should().Contain("artifact reservation is invalid");
    }

    [UnitTest]
    public async Task RetryAsync_PreviousAttemptProgressFailed_ReopensProgressSoTheNextTerminalStateIsRecorded()
    {
        var job = CustomCodeJob([]);
        var progressStore = new UniversalProgressStore();
        await progressStore.SetProgressAsync(job.OperationId, FailedAttemptProgress(job.OperationId));
        var store = CreateJobStore(job, _ => { });
        using var services = BuildServices(store, progressStore);

        await CreateConsole(services).RetryAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>(job.OperationId);
        progress.Should().NotBeNull();
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.AwaitingExecution);
        progress.Status.Should().Be(OperationStatus.Queued);
        progress.ErrorMessage.Should().BeNull();
        progress.CompletedAt.Should().BeNull();
        progress.StepsCompleted.Should().Be(0);
    }

    [UnitTest]
    public async Task RetryAsync_RetryNotAdmitted_RestoresPreviousAttemptProgress()
    {
        var job = CustomCodeJob([]);
        var failedAttempt = FailedAttemptProgress(job.OperationId);
        var progressStore = new UniversalProgressStore();
        await progressStore.SetProgressAsync(job.OperationId, failedAttempt);
        var store = CreateJobStore(job, _ => { });
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);
        using var services = BuildServices(store, progressStore);

        var act = async () => await CreateConsole(services)
            .RetryAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        await act.Should().ThrowAsync<ConsoleJobConflictException>();
        (await progressStore.GetProgressAsync<GeoprocessingProgress>(job.OperationId)).Should().Be(failedAttempt);
    }

    [UnitTest]
    public async Task RetryAsync_AnotherRetryAdmittedFirst_LeavesProgressOpenForThatAttempt()
    {
        var job = CustomCodeJob([]);
        var progressStore = new UniversalProgressStore();
        await progressStore.SetProgressAsync(job.OperationId, FailedAttemptProgress(job.OperationId));
        var admittedElsewhere = job with
        {
            Status = ExecutionJobStatus.Queued,
            ManualRetryGeneration = job.ManualRetryGeneration + 1
        };
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns(job, job, admittedElsewhere);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);
        using var services = BuildServices(store, progressStore);

        var act = async () => await CreateConsole(services)
            .RetryAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        await act.Should().ThrowAsync<ConsoleJobConflictException>();
        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>(job.OperationId);
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.AwaitingExecution);
    }

    [UnitTest]
    public async Task RetryAsync_NoWorkerForTheRuntimeProfile_ConflictsWithoutRequeueing()
    {
        var job = CustomCodeJob([]);
        ExecutionJobRecord? saved = null;
        var queue = Substitute.For<IJobQueue>();
        using var services = new ServiceCollection()
            .AddSingleton(CreateJobStore(job, record => saved = record))
            .AddSingleton(queue)
            .AddSingleton<ILeaseStore>(new InMemoryLeaseStore())
            .AddSingleton(new RuntimeProfileAvailability(presence: new StubJobWorkerPresence(RuntimeProfiles.Native)))
            .BuildServiceProvider();

        var retry = () => CreateConsole(services).RetryAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        await retry.Should().ThrowAsync<ConsoleJobConflictException>().WithMessage("*runtime profile*");
        saved.Should().BeNull();
        queue.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task RetryAsync_LayerPublishFailedBefore_StaysRunningAndCanRecordItsNextResult()
    {
        const string jobId = "publish-job-1";
        var job = LayerPublishJob(jobId);
        var progressStore = new UniversalProgressStore();
        await progressStore.SetProgressAsync(jobId, FailedPublishProgress(jobId));
        ExecutionJobRecord? retried = null;
        using var services = BuildServices(CreateJobStore(job, updated => retried = updated), progressStore);

        await CreateConsole(services).RetryAsync(new DefaultHttpContext(), jobId, CancellationToken.None);

        var reopened = (await progressStore.GetProgressAsync<LayerPublishJobProgress>(jobId))!;
        reopened.Status.Should().Be(OperationStatus.Queued);
        reopened.ErrorMessage.Should().BeNull();
        reopened.CompletedAt.Should().BeNull();
        reopened.RowsMaterialized.Should().Be(0);
        reopened.RowsTotal.Should().Be(100);

        var claimed = retried! with { Status = ExecutionJobStatus.Running, ClaimedBy = "worker" };
        var observed = await new LocalBatchComputeBackend(progressStore, []).ObserveAsync(claimed);
        observed.Status.Should().Be(ExecutionJobStatus.Running, "the failure belongs to the previous attempt");

        await LayerPublishJobWork.WritePhaseAsync(progressStore, jobId, OperationStatus.Processing, "Materializing", null);
        (await progressStore.GetProgressAsync(jobId))!.Status.Should().Be(OperationStatus.Processing);
    }

    private static ExecutionJobRecord LayerPublishJob(string jobId)
        => CustomCodeJob([]) with
        {
            OperationId = jobId,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.LayerPublish,
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = "local",
                WorkloadName = "layer-publish",
            },
        };

    private static LayerPublishJobProgress FailedPublishProgress(string jobId)
        => new()
        {
            OperationId = jobId,
            Status = OperationStatus.Failed,
            RowsMaterialized = 40,
            RowsTotal = 100,
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "previous attempt failed",
            CurrentPhase = "Failed",
        };

    internal static GeoprocessingProgress FailedAttemptProgress(string jobId)
        => GeoprocessingProgress.CreateForSubmittedJob(jobId) with
        {
            WorkflowStatus = GeoprocessingWorkflowStatus.Failed,
            CurrentStageStatus = GeoprocessingStageStatus.Failed,
            StepsCompleted = 3,
            TotalSteps = 3,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "previous attempt failed",
            CurrentPhase = "Failed"
        };

    private static IExecutionJobStore CreateJobStore(ExecutionJobRecord job, Action<ExecutionJobRecord> onSaved)
    {
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns(job);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                onSaved(call.Arg<ExecutionJobRecord>());
                return true;
            });
        return store;
    }

    private static ServiceProvider BuildServices(
        IExecutionJobStore store,
        IJobQueue queue,
        IEnumerable<IExecutionJobRetryGuard> guards)
    {
        var services = new ServiceCollection();
        services.AddSingleton(store);
        services.AddSingleton(queue);
        services.AddSingleton<ILeaseStore>(new InMemoryLeaseStore());
        foreach (var guard in guards)
        {
            services.AddSingleton(guard);
        }

        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildServices(IExecutionJobStore store, IUniversalProgressStore progressStore)
        => new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(Substitute.For<IJobQueue>())
            .AddSingleton(progressStore)
            .AddSingleton<ILeaseStore>(new InMemoryLeaseStore())
            .BuildServiceProvider();

    internal static ConsoleJobService CreateConsole(IServiceProvider services)
    {
        var authorization = Substitute.For<IOperatorAuthorizationEvaluator>();
        authorization.EvaluateAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<OperatorAuthorizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());
        var approval = Substitute.For<IOperatorApprovalEvaluator>();
        approval.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());
        return new ConsoleJobService(
            services,
            new OperatorApprovalGate(authorization, approval, NullLogger<OperatorApprovalGate>.Instance),
            NullLogger<ConsoleJobService>.Instance,
            TimeProvider.System);
    }

    private static string Receipt(int index, long bytes) => new CustomCodeArtifactDescriptor
    {
        JobId = "custom-job-1",
        Attempt = 1,
        Name = $"output{index}.bin",
        ObjectKey = $"gp/custom-artifacts/custom-job-1/a1/output{index}.bin",
        ContentType = "application/octet-stream",
        SizeBytes = bytes,
        State = "available",
    }.Serialize();

    internal static ExecutionJobRecord CustomCodeJob(IReadOnlyList<string> references) => new()
    {
        OperationId = "custom-job-1",
        Status = ExecutionJobStatus.Failed,
        AttemptCount = 1,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        RetryPolicy = new JobRetryPolicy { MaxAttempts = 3 },
        ArtifactReferences = references,
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            TargetKind = BatchComputeTargetKind.LocalProcess,
            Backend = "local",
            WorkloadName = "custom-code",
            RuntimeProfile = CustomCodeJobContract.RuntimeProfile,
        },
    };
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.CustomCode;
using Honua.Infrastructure.Authentication;
using Honua.Migration;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.Jobs;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    public async Task GetDiagnosticsAsync_CustomCodeGuardRefuses_ReportsRetryDisallowed()
    {
        var invalidReceipt = Receipt(0, 1).Replace("custom-job-1", "other-job", StringComparison.Ordinal);
        var job = CustomCodeJob([invalidReceipt]);
        var store = CreateJobStore(job, _ => { });
        var queue = Substitute.For<IJobQueue>();
        using var services = BuildServices(store, queue, [new CustomCodeArtifactRetryGuard()]);
        var console = CreateConsole(services);

        var diagnostics = await console.GetDiagnosticsAsync(new DefaultHttpContext(), job.OperationId, null, null, CancellationToken.None);

        diagnostics.Should().NotBeNull();
        diagnostics!.Attempt.Retry.Allowed.Should().BeFalse();
        diagnostics.Attempt.Retry.DisabledReason.Should().Contain("artifact reservation is invalid");
    }

    [UnitTest]
    public async Task GetActionsAndDiagnostics_UnpublishedExport_ReportRetryDisallowed()
    {
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var job = CreateUnpublishedExportJob("exp-1", createdAt);
        using var services = BuildUnpublishedExportServices(job, createdAt);
        var console = CreateConsole(services);

        var actions = await console.GetActionsAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);
        var diagnostics = await console.GetDiagnosticsAsync(new DefaultHttpContext(), job.OperationId, null, null, CancellationToken.None);

        var retry = actions!.Actions.Single(action => action.Name == "retry");
        retry.Allowed.Should().BeFalse();
        retry.DisabledReason.Should().Contain("unpublished");
        diagnostics!.Attempt.Retry.Allowed.Should().BeFalse();
        diagnostics.Attempt.Retry.DisabledReason.Should().Contain("unpublished");
    }

    private static ExecutionJobRecord CreateUnpublishedExportJob(string exportId, DateTimeOffset createdAt) => new()
    {
        OperationId = "export-job-1",
        Status = ExecutionJobStatus.Failed,
        AttemptCount = 1,
        CreatedAt = createdAt,
        UpdatedAt = createdAt,
        RetryPolicy = new JobRetryPolicy { MaxAttempts = 3 },
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.TileCache,
            TargetKind = BatchComputeTargetKind.LocalProcess,
            Backend = "local",
            WorkloadName = "tile-export",
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TileCacheJobParameterKeys.Operation] = TileCacheExecutionSpecBuilder.ExportOperation,
                [TileCacheJobParameterKeys.ExportId] = exportId
            }
        }
    };

    private static ServiceProvider BuildUnpublishedExportServices(ExecutionJobRecord job, DateTimeOffset createdAt)
    {
        var markerBytes = JsonSerializer.SerializeToUtf8Bytes(
            new ExportUnpublishedMarker
            {
                ExportId = "exp-1",
                ServiceId = "svc",
                LayerId = "0",
                UnpublishedAt = createdAt.AddMinutes(1)
            },
            ExportVersionJsonContext.Default.ExportUnpublishedMarker);
        var storage = Substitute.For<ICloudFileStorage>();
        var unpublishedKey = ExportStore.Create(storage, new CloudStorageOptions(), "exp-1").UnpublishedKey;
        storage.DownloadAsync(unpublishedKey, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream?>(new MemoryStream(markerBytes)));
        return new ServiceCollection()
            .AddSingleton(CreateJobStore(job, _ => { }))
            .AddSingleton(Substitute.For<IJobQueue>())
            .AddSingleton(storage)
            .Configure<CloudStorageOptions>(_ => { })
            .Configure<GeoprocessingExecutorOptions>(_ => { })
            .BuildServiceProvider();
    }

    [UnitTest]
    public async Task RetryAsync_WithCommittedEffect_PreservesCommittedEffectInArtifactReferences()
    {
        const string receipt = "layer-sink-receipt-1";
        var job = CustomCodeJob([]) with
        {
            Status = ExecutionJobStatus.Cancelled,
            CommittedEffectReferences = [receipt],
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = "local",
                WorkloadName = "layer-sink"
            }
        };
        ExecutionJobRecord? saved = null;
        var store = CreateJobStore(job, updated => saved = updated);
        using var services = BuildServices(store, Substitute.For<IJobQueue>(), []);
        var console = CreateConsole(services);

        var response = await console.RetryAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        response.Should().NotBeNull();
        saved.Should().NotBeNull();
        saved!.ArtifactReferences.Should().Contain(receipt);
    }

    [UnitTest]
    public async Task GetStepsAndDiagnostics_UseConsistentRedactedLabelForNonLinkReference()
    {
        const string reference = "data:text/plain;base64,aGk=";
        var job = CustomCodeJob([reference]) with { Status = ExecutionJobStatus.Succeeded };
        using var services = BuildStepServices(job);
        var console = CreateConsole(services);

        var artifacts = await console.GetArtifactsAsync(new DefaultHttpContext(), job.OperationId, null, 10, CancellationToken.None);
        var steps = await console.GetStepsAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);
        var diagnostics = await console.GetDiagnosticsAsync(new DefaultHttpContext(), job.OperationId, null, null, CancellationToken.None);

        var expectedId = artifacts!.Items.Single().ArtifactId;
        expectedId.Should().StartWith("redacted-");
        steps!.Steps.Single().Artifacts!.Single().Label.Should().Be(expectedId);
        diagnostics!.Steps.Single().Artifacts!.Single().Label.Should().Be(expectedId);
    }

    [UnitTest]
    public async Task GetStepsAsync_ArtifactLookupFailure_LogsRedactedIdentifier()
    {
        const string reference = "data:text/plain;base64,aGk=";
        var job = CustomCodeJob([reference]) with { Status = ExecutionJobStatus.Succeeded };
        var artifactStore = Substitute.For<IArtifactStore>();
        artifactStore.GetAsync(reference, Arg.Any<CancellationToken>())
            .Returns<Task<Artifact?>>(_ => throw new InvalidOperationException("lookup failed"));
        var logger = Substitute.For<ILogger<ConsoleJobService>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        using var services = BuildStepServices(job, artifactStore);

        var steps = await CreateConsole(services, logger).GetStepsAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        steps!.Steps.Single().Artifacts!.Single().Label.Should().StartWith("redacted-");
        var logged = logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments()[2]?.ToString() ?? string.Empty)
            .ToArray();
        logged.Should().Contain(message => message.Contains("redacted-", StringComparison.Ordinal));
        logged.Should().NotContain(message => message.Contains(reference, StringComparison.Ordinal));
    }

    private static ServiceProvider BuildStepServices(ExecutionJobRecord job, IArtifactStore? artifactStore = null)
    {
        var logStore = Substitute.For<IExecutionLogStore>();
        logStore.TailAsync(job.OperationId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionLogTail
            {
                TotalCount = 1,
                Items = [new ExecutionLogEntry { Timestamp = DateTimeOffset.UtcNow, Level = ExecutionLogLevel.Info, Phase = "Complete", Message = "Completed" }]
            });
        var collection = new ServiceCollection()
            .AddSingleton(CreateJobStore(job, _ => { }))
            .AddSingleton(logStore)
            .AddSingleton(Substitute.For<IJobQueue>())
            .Configure<GeoprocessingExecutorOptions>(_ => { });
        if (artifactStore is not null)
        {
            collection.AddSingleton(artifactStore);
        }

        return collection.BuildServiceProvider();
    }

    [UnitTest]
    public async Task GetDetailAsync_ReadOnlyPrincipal_OmitsWorkerAndProviderIdentifiers()
    {
        var job = CustomCodeJob([]) with
        {
            ClaimedBy = "worker-node-1",
            ProviderOperationId = "provider-op-42"
        };
        var store = CreateJobStore(job, _ => { });
        var logStore = Substitute.For<IExecutionLogStore>();
        logStore.GetLogsAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns([]);
        var collection = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(logStore)
            .AddSingleton(Substitute.For<IJobQueue>())
            .Configure<GeoprocessingExecutorOptions>(_ => { });
        using var services = collection.BuildServiceProvider();
        var console = CreateReadOnlyConsole(services);

        var detail = await console.GetDetailAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        detail.Should().NotBeNull();
        detail!.ClaimedBy.Should().BeNull();
        detail.ProviderOperationId.Should().BeNull();
    }

    [UnitTest]
    public async Task GetDetailAsync_ExecutePrincipal_IncludesWorkerAndProviderIdentifiers()
    {
        var job = CustomCodeJob([]) with
        {
            ClaimedBy = "worker-node-1",
            ProviderOperationId = "provider-op-42"
        };
        var store = CreateJobStore(job, _ => { });
        var logStore = Substitute.For<IExecutionLogStore>();
        logStore.GetLogsAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns([]);
        var collection = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(logStore)
            .AddSingleton(Substitute.For<IJobQueue>())
            .Configure<GeoprocessingExecutorOptions>(_ => { });
        using var services = collection.BuildServiceProvider();
        var console = CreateConsole(services);

        var detail = await console.GetDetailAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        detail.Should().NotBeNull();
        detail!.ClaimedBy.Should().Be("worker-node-1");
        detail.ProviderOperationId.Should().Be("provider-op-42");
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
        services.Configure<GeoprocessingExecutorOptions>(_ => { });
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

    internal static ConsoleJobService CreateConsole(
        IServiceProvider services,
        ILogger<ConsoleJobService>? logger = null)
        => BuildConsoleService(services, logger, _ => AccessDecision.Allowed());

    private static ConsoleJobService CreateReadOnlyConsole(IServiceProvider services)
        => BuildConsoleService(services, null, request =>
            request.Operation == OperatorOperation.Execute
                ? AccessDecision.Forbidden("execute permission required")
                : AccessDecision.Allowed());

    private static ConsoleJobService BuildConsoleService(
        IServiceProvider services,
        ILogger<ConsoleJobService>? logger,
        Func<OperatorAuthorizationRequest, AccessDecision> decide)
    {
        var authorization = Substitute.For<IOperatorAuthorizationEvaluator>();
        authorization.EvaluateAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<OperatorAuthorizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(call => decide(call.Arg<OperatorAuthorizationRequest>()));
        var approval = Substitute.For<IOperatorApprovalEvaluator>();
        approval.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());
        return new ConsoleJobService(
            services,
            new OperatorApprovalGate(authorization, approval, NullLogger<OperatorApprovalGate>.Instance),
            logger ?? NullLogger<ConsoleJobService>.Instance,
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

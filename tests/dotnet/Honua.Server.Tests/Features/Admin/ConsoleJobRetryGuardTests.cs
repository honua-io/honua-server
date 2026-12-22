// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.CustomCode;
using Honua.Infrastructure.Authentication;
using Honua.Migration;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.Jobs;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit.Attributes;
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
        var job = new ExecutionJobRecord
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
                    [TileCacheJobParameterKeys.ExportId] = "exp-1"
                }
            }
        };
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
        var cloudOptions = new CloudStorageOptions();
        var unpublishedKey = ExportStore.Create(storage, cloudOptions, "exp-1").UnpublishedKey;
        storage.DownloadAsync(unpublishedKey, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream?>(new MemoryStream(markerBytes)));
        var store = CreateJobStore(job, _ => { });
        var collection = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(Substitute.For<IJobQueue>())
            .AddSingleton(storage)
            .Configure<CloudStorageOptions>(_ => { })
            .Configure<GeoprocessingExecutorOptions>(_ => { });
        using var services = collection.BuildServiceProvider();
        var console = CreateConsole(services);

        var actions = await console.GetActionsAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);
        var diagnostics = await console.GetDiagnosticsAsync(new DefaultHttpContext(), job.OperationId, null, null, CancellationToken.None);

        var retry = actions!.Actions.Single(action => action.Name == "retry");
        retry.Allowed.Should().BeFalse();
        retry.DisabledReason.Should().Contain("unpublished");
        diagnostics!.Attempt.Retry.Allowed.Should().BeFalse();
        diagnostics.Attempt.Retry.DisabledReason.Should().Contain("unpublished");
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
        var job = CustomCodeJob([reference]) with
        {
            Status = ExecutionJobStatus.Succeeded
        };
        var store = CreateJobStore(job, _ => { });
        var logStore = Substitute.For<IExecutionLogStore>();
        logStore.TailAsync(job.OperationId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionLogTail
            {
                TotalCount = 1,
                Items =
                [
                    new ExecutionLogEntry
                    {
                        Timestamp = DateTimeOffset.UtcNow,
                        Level = ExecutionLogLevel.Info,
                        Phase = "Complete",
                        Message = "Completed"
                    }
                ]
            });
        var collection = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(logStore)
            .AddSingleton(Substitute.For<IJobQueue>())
            .Configure<GeoprocessingExecutorOptions>(_ => { });
        using var services = collection.BuildServiceProvider();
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
        var job = CustomCodeJob([reference]) with
        {
            Status = ExecutionJobStatus.Succeeded
        };
        var store = CreateJobStore(job, _ => { });
        var logStore = Substitute.For<IExecutionLogStore>();
        logStore.TailAsync(job.OperationId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionLogTail
            {
                TotalCount = 1,
                Items =
                [
                    new ExecutionLogEntry
                    {
                        Timestamp = DateTimeOffset.UtcNow,
                        Level = ExecutionLogLevel.Info,
                        Phase = "Complete",
                        Message = "Completed"
                    }
                ]
            });
        var artifactStore = Substitute.For<IArtifactStore>();
        artifactStore.GetAsync(reference, Arg.Any<CancellationToken>())
            .Returns<Task<Artifact?>>(_ => throw new InvalidOperationException("lookup failed"));
        var capturingLogger = new CapturingLogger<ConsoleJobService>();
        var collection = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(logStore)
            .AddSingleton(artifactStore)
            .AddSingleton(Substitute.For<IJobQueue>());
        using var services = collection.BuildServiceProvider();
        var console = CreateConsole(services, capturingLogger);

        var steps = await console.GetStepsAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        steps!.Steps.Single().Artifacts!.Single().Label.Should().StartWith("redacted-");
        capturingLogger.Messages.Should().Contain(message => message.Contains("redacted-", StringComparison.Ordinal));
        capturingLogger.Messages.Should().NotContain(message => message.Contains(reference, StringComparison.Ordinal));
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
        var console = CreateConsole(services, allowExecute: false);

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
        var console = CreateConsole(services, allowExecute: true);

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
        store.GetAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns(job, admittedElsewhere);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);
        using var services = BuildServices(store, progressStore);

        var act = async () => await CreateConsole(services)
            .RetryAsync(new DefaultHttpContext(), job.OperationId, CancellationToken.None);

        await act.Should().ThrowAsync<ConsoleJobConflictException>();
        var progress = await progressStore.GetProgressAsync<GeoprocessingProgress>(job.OperationId);
        progress!.WorkflowStatus.Should().Be(GeoprocessingWorkflowStatus.AwaitingExecution);
    }

    private static GeoprocessingProgress FailedAttemptProgress(string jobId)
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
            .BuildServiceProvider();

    private static ConsoleJobService CreateConsole(
        IServiceProvider services,
        ILogger<ConsoleJobService>? logger = null,
        bool allowExecute = true)
    {
        var authorization = Substitute.For<IOperatorAuthorizationEvaluator>();
        authorization.EvaluateAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<OperatorAuthorizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<OperatorAuthorizationRequest>();
                return request.Operation == OperatorOperation.Execute && !allowExecute
                    ? AccessDecision.Forbidden("execute permission required")
                    : AccessDecision.Allowed();
            });
        var approval = Substitute.For<IOperatorApprovalEvaluator>();
        approval.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());
        return new ConsoleJobService(
            services,
            new OperatorApprovalGate(authorization, approval, NullLogger<OperatorApprovalGate>.Instance),
            logger ?? NullLogger<ConsoleJobService>.Instance,
            TimeProvider.System);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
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

    private static ExecutionJobRecord CustomCodeJob(IReadOnlyList<string> references) => new()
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

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests;

public sealed class AuditFixPlatform_JobsCloudTests
{
    [UnitTest]
    public async Task CJOB01_JobExecutionService_DoesNotDispatchIncompatibleRuntimeProfileToSingleExecutor()
    {
        var now = DateTimeOffset.UtcNow;
        var durable = new ExecutionJobRecord
        {
            OperationId = "cjob01-op",
            Status = ExecutionJobStatus.Provisioning,
            ClaimedBy = "worker-1",
            ClaimedAt = now,
            LastHeartbeatAt = now,
            AttemptCount = 1,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Export,
                WorkloadName = "export",
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = LocalBatchComputeBackend.BackendId,
                RuntimeProfile = "tile-export-v2",
            },
        };

        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(durable.OperationId, Arg.Any<CancellationToken>()).Returns(_ => durable);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                durable = call.Arg<ExecutionJobRecord>() with { Version = durable.Version + 1 };
                return true;
            });

        var queue = Substitute.For<IJobQueue>();
        var exportExec = new CountingExecutor(ExecutionJobKind.Export, RuntimeProfiles.DefaultAccepted);
        var tileExec = new CountingExecutor(ExecutionJobKind.TileCache, new HashSet<string>(StringComparer.Ordinal) { "tile-export-v2" });

        using var service = new JobExecutionService(
            queue,
            store,
            [exportExec, tileExec],
            new ExecutionJobCancellationTokens(),
            [],
            logStore: null,
            NullLogger<JobExecutionService>.Instance);

        await InvokeProcessJobAsync(service, durable.OperationId, durable.ClaimedBy!);

        exportExec.Calls.Should().Be(0, "an Export executor accepting only 'managed' must never execute a 'tile-export-v2' job");
        tileExec.Calls.Should().Be(0);
        durable.Status.Should().Be(ExecutionJobStatus.Queued);
    }

    [UnitTest]
    public async Task CJOB02_JobExecutionService_RetriesBenignCasConflictDuringPartitionLeasedFinalization()
    {
        var now = DateTimeOffset.UtcNow;
        var durable = new ExecutionJobRecord
        {
            OperationId = "cjob02-op",
            Status = ExecutionJobStatus.Provisioning,
            ClaimedBy = "worker-1",
            ClaimedAt = now,
            LastHeartbeatAt = now,
            AttemptCount = 1,
            CreatedAt = now,
            UpdatedAt = now,
            Concurrency = new OperationConcurrencyPolicy { PartitionKey = "partition-a", RequiresExclusiveLease = true },
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Export,
                WorkloadName = "export",
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = LocalBatchComputeBackend.BackendId,
            },
        };

        var conflictInjected = false;
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(durable.OperationId, Arg.Any<CancellationToken>()).Returns(_ => durable);
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.RenewLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                durable = call.Arg<ExecutionJobRecord>() with { Version = durable.Version + 1 };
                return true;
            });
        store.TrySetIfLeaseOwnedAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<OwnedJobLease>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var next = call.Arg<ExecutionJobRecord>();
                if (next.Status == ExecutionJobStatus.Succeeded && !conflictInjected)
                {
                    conflictInjected = true;
                    // Benign concurrent version bump while the lease is still owned.
                    durable = durable with { Version = durable.Version + 1, CurrentPhase = "Progress tick", UpdatedAt = DateTimeOffset.UtcNow };
                    return false;
                }

                durable = next with { Version = durable.Version + 1 };
                return true;
            });

        var queue = Substitute.For<IJobQueue>();
        var executor = new SucceedingExecutor(ExecutionJobKind.Export);

        using var service = new JobExecutionService(
            queue,
            store,
            [executor],
            new ExecutionJobCancellationTokens(),
            [],
            logStore: null,
            NullLogger<JobExecutionService>.Instance);

        await InvokeProcessJobAsync(service, durable.OperationId, durable.ClaimedBy!);

        conflictInjected.Should().BeTrue();
        durable.Status.Should().Be(ExecutionJobStatus.Succeeded, "a benign CAS conflict while the partition lease is still owned must retry instead of abandoning and requeuing");
    }

    [UnitTest]
    public async Task CJOB03_LocalProcessPoolBatchComputeBackend_PreservesTerminalOutcomeAcrossSecondObserve()
    {
        var truePath = File.Exists("/usr/bin/true") ? "/usr/bin/true" : "/bin/true";
        using var backend = new LocalProcessPoolBatchComputeBackend(
            Options.Create(new LocalProcessPoolOptions
            {
                MaxConcurrentProcesses = 2,
                WorkerContracts =
                [
                    new LocalProcessWorkerContractOptions
                    {
                        Executable = truePath,
                        IsSelfContained = true,
                        MaxSupportedContractVersion = 1,
                    },
                ],
            }),
            NullLogger<LocalProcessPoolBatchComputeBackend>.Instance);

        var now = DateTimeOffset.UtcNow;
        var job = new ExecutionJobRecord
        {
            OperationId = "cjob03-op",
            Status = ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "test",
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = LocalProcessPoolBatchComputeBackend.AdapterBackendName,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [LocalProcessParameterKeys.Executable] = truePath,
                },
            },
        };

        var started = await backend.StartAsync(job);
        started.Status.Should().Be(ExecutionJobStatus.Running);
        var running = job with { Status = ExecutionJobStatus.Running, ProviderOperationId = started.ProviderOperationId };

        BatchComputeObservation firstTerminal = default!;
        for (var i = 0; i < 40; i++)
        {
            firstTerminal = await backend.ObserveAsync(running);
            if (firstTerminal.Status.IsTerminal())
            {
                break;
            }

            await Task.Delay(25);
        }

        firstTerminal.Status.Should().Be(ExecutionJobStatus.Succeeded);

        // Simulate a retryable persistence CAS conflict: second ObserveAsync must still return Succeeded.
        var secondObserve = await backend.ObserveAsync(running);
        secondObserve.Status.Should().Be(ExecutionJobStatus.Succeeded);
    }

    [UnitTest]
    public async Task CJOB04_ExecutionJobReconciler_ClearsClaimFieldsWhenRequeuingFailedRemoteJob()
    {
        var now = DateTimeOffset.UtcNow;
        var durable = new ExecutionJobRecord
        {
            OperationId = "cjob04-op",
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = "batch-1",
            AttemptCount = 1,
            ClaimedBy = "worker-1",
            ClaimedAt = now,
            LastHeartbeatAt = now,
            RetryPolicy = new JobRetryPolicy { MaxAttempts = 3, BaseDelay = TimeSpan.FromSeconds(1) },
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "test",
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
            },
        };

        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(durable.OperationId, Arg.Any<CancellationToken>()).Returns(_ => durable);
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                durable = call.Arg<ExecutionJobRecord>() with { Version = durable.Version + 1 };
                return true;
            });

        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new BatchComputeBackendCapabilities { SupportsRetry = true, SupportsProgressPolling = true });
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation { Status = ExecutionJobStatus.Failed, Message = "OOM" });

        var reconciler = new ExecutionJobReconciler(
            store,
            [backend],
            Substitute.For<IUniversalProgressStore>(),
            NullLogger<ExecutionJobReconciler>.Instance);

        await reconciler.ReconcileExecutionJobAsync(durable.OperationId, CancellationToken.None);

        durable.Status.Should().Be(ExecutionJobStatus.Queued);
        durable.ProviderOperationId.Should().BeNull();
        durable.ClaimedBy.Should().BeNull();
        durable.ClaimedAt.Should().BeNull();
        durable.LastHeartbeatAt.Should().BeNull();
    }

    [UnitTest]
    public async Task CJOB05_JobReconciliationService_ClearsProviderOperationIdAndCancelsRemoteOnImportTimeout()
    {
        var claimedAt = DateTimeOffset.UtcNow.AddHours(-2);
        var durable = new ExecutionJobRecord
        {
            OperationId = "cjob05-op",
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = "batch-1",
            AttemptCount = 1,
            ClaimedBy = "worker-1",
            ClaimedAt = claimedAt,
            LastHeartbeatAt = DateTimeOffset.UtcNow,
            TimeoutPolicy = new JobTimeoutPolicy { MaxDuration = TimeSpan.FromMinutes(10) },
            CreatedAt = claimedAt,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.GeoservicesImport,
                WorkloadName = "geoservices-import",
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
            },
        };

        var store = Substitute.For<IExecutionJobStore>();
        store.ListActiveAsync(null, null, Arg.Any<CancellationToken>()).Returns(_ => [durable]);
        store.GetAsync(durable.OperationId, Arg.Any<CancellationToken>()).Returns(_ => durable);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                durable = call.Arg<ExecutionJobRecord>() with { Version = durable.Version + 1 };
                return true;
            });

        var queue = Substitute.For<IJobQueue>();
        var claimReconciler = Substitute.For<IQueueClaimReconciler>();
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation { Status = ExecutionJobStatus.Cancelled });

        using var service = new JobReconciliationService(
            store,
            queue,
            claimReconciler,
            new ExecutionJobCancellationTokens(),
            [],
            logStore: null,
            NullLogger<JobReconciliationService>.Instance,
            new JobReconciliationContext(Backends: [backend]));

        await service.SweepActiveJobsAsync(CancellationToken.None);

        durable.Status.Should().Be(ExecutionJobStatus.Queued);
        durable.ProviderOperationId.Should().BeNull();
        await backend.Received(1).CancelAsync(
            Arg.Is<ExecutionJobRecord>(j => j.OperationId == "cjob05-op" && j.ProviderOperationId == "batch-1"),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public void CJOB07_ExecutionWorkerLaunchEnvironment_IsCaseInsensitiveForReservedNames()
    {
        ExecutionWorkerLaunchEnvironment.IsReserved("HONUA_OPERATION_ID").Should().BeTrue();
        ExecutionWorkerLaunchEnvironment.IsReserved("honua_operation_id").Should().BeTrue();
        ExecutionWorkerLaunchEnvironment.IsReserved("Honua_Execution_Attempt").Should().BeTrue();
        ExecutionWorkerLaunchEnvironment.IsReserved("USER_DEFINED_VAR").Should().BeFalse();
    }

    [UnitTest]
    public async Task CJOB08_AzureMonitorLogsQueryClient_ValidatesEndpointAndRedactsErrorBody()
    {
        var httpAct = () => AzureMonitorLogsQueryClient.ResolveEndpoint("http://attacker.example");
        httpAct.Should().Throw<ArgumentException>();

        var foreignAct = () => AzureMonitorLogsQueryClient.ResolveEndpoint("https://attacker.example");
        foreignAct.Should().Throw<ArgumentException>();

        AzureMonitorLogsQueryClient.ResolveEndpoint("https://api.loganalytics.io")
            .Should().Be(new Uri("https://api.loganalytics.io"));
        AzureMonitorLogsQueryClient.ResolveEndpoint("https://api.loganalytics.us")
            .Should().Be(new Uri("https://api.loganalytics.us"));
        AzureMonitorLogsQueryClient.ResolveEndpoint("http://127.0.0.1:8080")
            .Should().Be(new Uri("http://127.0.0.1:8080"));

        // Verify EnsureSuccessAsync redacts raw response body.
        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("Bearer eyJhbGciOiJSUzI1NiJ9.SECRET_LEAK", Encoding.UTF8, "text/plain"),
        };

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            AzureMonitorLogsQueryClient.EnsureSuccessAsync(response, CancellationToken.None));
        ex.Message.Should().Contain("400");
        ex.Message.Should().NotContain("SECRET_LEAK");
    }

    [UnitTest]
    public async Task INFRA05_AwsEcsAlbDeployBackend_RejectsCanaryRampInSingleServiceModeWithoutAlbArns()
    {
        var clients = new AwsEcsAlbDeployClients(Substitute.For<IAwsAlbClient>(), Substitute.For<IAwsEcsClient>());
        var backend = new AwsEcsAlbDeployBackend(clients, NullLogger<AwsEcsAlbDeployBackend>.Instance);

        var spec = new DeployOperationSpec
        {
            TargetId = "prod-ecs",
            TargetName = "prod-ecs",
            Environment = "prod",
            TargetKind = DeployTargetKind.AwsEcs,
            Backend = AwsEcsAlbDeployBackend.AdapterBackendName,
            DesiredRevision = "123456789012.dkr.ecr.us-east-1.amazonaws.com/honua@sha256:" + new string('a', 64),
            CanaryRamp = new CanaryRampSpec { StepWeights = [10, 50, 100], StepBakeDuration = TimeSpan.FromMinutes(5) },
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["aws.ecs.cluster"] = "honua-prod",
                ["aws.ecs.canary_service"] = "honua-api",
                ["telemetry.connection"] = "cw-prod",
            },
        };

        var plan = await backend.PlanAsync(spec, CancellationToken.None);
        plan.IsReadyToSubmit.Should().BeFalse("single-service deploy without ALB ARNs cannot execute a CanaryRamp");
        plan.BlockingReasons.Should().Contain(r => r.Contains("aws.alb.listener_rule_arn", StringComparison.Ordinal));
    }

    private static Task InvokeProcessJobAsync(JobExecutionService service, string operationId, string workerId)
    {
        var method = typeof(JobExecutionService).GetMethod(
            "ProcessJobAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull();
        return (Task)method!.Invoke(service, [operationId, workerId, CancellationToken.None])!;
    }

    private sealed class CountingExecutor(ExecutionJobKind kind, IReadOnlySet<string> acceptedProfiles) : IJobExecutor
    {
        public int Calls { get; private set; }

        public ExecutionJobKind Kind => kind;

        public IReadOnlySet<string> AcceptedRuntimeProfiles => acceptedProfiles;

        public Task<JobExecutionResult> ExecuteAsync(ExecutionJobRecord job, IJobExecutionContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(JobExecutionResult.Succeeded());
        }
    }

    private sealed class SucceedingExecutor(ExecutionJobKind kind) : IJobExecutor
    {
        public ExecutionJobKind Kind => kind;

        public Task<JobExecutionResult> ExecuteAsync(ExecutionJobRecord job, IJobExecutionContext context, CancellationToken cancellationToken)
            => Task.FromResult(JobExecutionResult.Succeeded());
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Infrastructure.SharedCaching;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests;

[Collection("Unit")]
public sealed class ServerControlPlaneHardeningTests
{
    [UnitTest]
    public async Task ArgoRolloutsDeployBackend_MissingTargetContainerInMultiContainerPod_FailsClosed()
    {
        var client = Substitute.For<IArgoRolloutsClient>();
        client.GetRolloutAsync("prod", "honua-api", Arg.Any<CancellationToken>())
            .Returns(new ArgoRolloutState
            {
                Name = "honua-api",
                Phase = ArgoRolloutPhase.Healthy,
                PodTemplateImage = "envoyproxy/envoy:v1.30",
                Containers = [new ArgoRolloutContainer("envoy-sidecar", "envoyproxy/envoy:v1.30")]
            });
        var backend = new KubernetesArgoRolloutsDeployBackend(client, NullLogger<KubernetesArgoRolloutsDeployBackend>.Instance);

        var result = await backend.StartAsync(CreateArgoOperation());

        result.Status.Should().Be(WorkflowOperationStatus.Failed);
        await client.DidNotReceiveWithAnyArgs().SetImageAsync(default!, default!, default!, default!, default);
    }

    [UnitTheory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("https://[::ffff:169.254.169.254]/latest/meta-data/")]
    [InlineData("https://[fe80::1]/artifacts")]
    [InlineData("https://[fd00:ec2::254]/latest/meta-data/")]
    [InlineData("https://0.0.0.0/artifacts")]
    [InlineData("https://10.0.0.1/artifacts")]
    public async Task AzureBatch_DisallowedOutputContainerUrls_AreRejected(string outputUrl)
    {
        var client = Substitute.For<IAzureBatchClient>();
        var backend = new AzureBatchComputeBackend(client, NullLogger<AzureBatchComputeBackend>.Instance);

        var result = await backend.StartAsync(CreateAzureJob(new()
        {
            ["azure.storage.output_container_url"] = outputUrl
        }));

        result.Status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task AzureBatch_DisallowedParameters_AreRejected()
    {
        var client = Substitute.For<IAzureBatchClient>();
        var backend = new AzureBatchComputeBackend(client, NullLogger<AzureBatchComputeBackend>.Instance);

        (await backend.StartAsync(CreateAzureJob(new() { ["azure.batch.command_line"] = "/bin/sh -c id" })))
            .Status.Should().Be(ExecutionJobStatus.Failed);
        (await backend.StartAsync(CreateAzureJob(new() { ["azure.batch.container_run_options"] = "--privileged" })))
            .Status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task AzureBatch_RestampsWorkloadIdentityAndClampsTimeoutAndRetries()
    {
        AzureBatchJobSubmission? captured = null;
        var client = Substitute.For<IAzureBatchClient>();
        client.GetPoolStateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new AzureBatchPoolState { PoolId = "pool-1", State = "active", DedicatedNodes = 1 });
        client.CreateJobAsync(Arg.Do<AzureBatchJobSubmission>(s => captured = s), Arg.Any<CancellationToken>())
            .Returns(HttpStatusCode.Created);
        var backend = new AzureBatchComputeBackend(client, NullLogger<AzureBatchComputeBackend>.Instance);

        var result = await backend.StartAsync(CreateAzureJob(new()
        {
            ["env.HONUA_WORKLOAD_NAME"] = "spoofed",
            ["env.HONUA_WORKLOAD_ID"] = "spoofed-id",
            ["azure.batch.max_task_retry_count"] = "9999",
            ["azure.batch.task_timeout_minutes"] = "200000000"
        }));

        result.Status.Should().Be(ExecutionJobStatus.Queued);
        captured.Should().NotBeNull();
        captured!.EnvironmentSettings["HONUA_WORKLOAD_NAME"].Should().Be("actual-workload");
        captured.EnvironmentSettings["HONUA_WORKLOAD_ID"].Should().Be("wl-1");
        captured.MaxTaskRetryCount.Should().Be(10);
        captured.TaskTimeout.Should().Be(TimeSpan.FromDays(7));
    }

    [UnitTest]
    public void BatchJobNames_LongSharedPrefix_ProduceDistinctHashSuffixedNames()
    {
        var prefix = new string('a', 60);
        var firstId = $"{prefix}-111111111111";
        var secondId = $"{prefix}-222222222222";

        var k8sFirst = KubernetesJobBatchComputeBackend.BuildJobName(firstId);
        var k8sSecond = KubernetesJobBatchComputeBackend.BuildJobName(secondId);
        k8sFirst.Should().NotBe(k8sSecond);
        k8sFirst.Length.Should().BeLessOrEqualTo(63);
        k8sSecond.Length.Should().BeLessOrEqualTo(63);

        var azFirst = AzureBatchComputeBackend.BuildJobId(firstId);
        var azSecond = AzureBatchComputeBackend.BuildJobId(secondId);
        azFirst.Should().NotBe(azSecond);
        azFirst.Length.Should().BeLessOrEqualTo(64);
        azSecond.Length.Should().BeLessOrEqualTo(64);
    }

    [UnitTest]
    public async Task TransitionObservingStore_PassesIncrementedVersionAndListenerRetriesCas()
    {
        var stored = CreateRolledBackOperation();
        var inner = CreateCasWorkflowStore(() => stored, updated => stored = updated);
        var invalidator = Substitute.For<ICdnInvalidator>();
        invalidator.InvalidateAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new CdnInvalidationResult(CdnInvalidationOutcome.Failed, "AccessDenied"));

        TransitionObservingWorkflowOperationStore? observedStore = null;
        var services = new ServiceCollection()
            .AddSingleton<IWorkflowOperationStore>(_ => observedStore!)
            .BuildServiceProvider();
        var listener = new CdnInvalidationTransitionListener(
            new CdnInvalidationService(invalidator, NullLogger<CdnInvalidationService>.Instance), services);
        observedStore = new TransitionObservingWorkflowOperationStore(
            inner, [listener], NullLogger<TransitionObservingWorkflowOperationStore>.Instance);

        var updated = await observedStore.TrySetAsync(stored);

        updated.Should().BeTrue();
        stored.Version.Should().Be(6);
        stored.Warnings.Should().ContainSingle(w => w.Contains("AccessDenied", StringComparison.Ordinal));
    }

    private static WorkflowOperationRecord CreateArgoOperation() => new()
    {
        OperationId = "op-argo-missing",
        Kind = WorkflowOperationKind.Deploy,
        Status = WorkflowOperationStatus.Planned,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        CurrentPhase = "Planned",
        Deploy = new DeployOperationSpec
        {
            TargetId = "t1",
            TargetKind = DeployTargetKind.Kubernetes,
            Backend = KubernetesArgoRolloutsDeployBackend.AdapterBackendName,
            TargetName = "honua-api",
            Environment = "prod",
            DesiredRevision = "ghcr.io/honua/server:v2",
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [KubernetesArgoRolloutsDeployBackend.NamespaceParameter] = "prod",
                [KubernetesArgoRolloutsDeployBackend.RolloutNameParameter] = "honua-api",
                [KubernetesArgoRolloutsDeployBackend.ContainerNameParameter] = "honua"
            }
        }
    };

    private static WorkflowOperationRecord CreateRolledBackOperation() => new()
    {
        OperationId = "op-cas",
        Kind = WorkflowOperationKind.Deploy,
        Status = WorkflowOperationStatus.RolledBack,
        Version = 4,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        CurrentPhase = "Done"
    };

    private static IWorkflowOperationStore CreateCasWorkflowStore(
        Func<WorkflowOperationRecord> read,
        Action<WorkflowOperationRecord> write)
    {
        var store = Substitute.For<IWorkflowOperationStore>();
        store.TrySetAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var incoming = call.Arg<WorkflowOperationRecord>();
                if (incoming.Version != read().Version)
                {
                    return false;
                }

                write(incoming with { Version = incoming.Version + 1 });
                return true;
            });
        store.GetAsync("op-cas", Arg.Any<CancellationToken>()).Returns(_ => read());
        return store;
    }

    private static ExecutionJobRecord CreateAzureJob(Dictionary<string, string> overrides)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["azure.batch.account_url"] = "https://acct.eastus.batch.azure.com",
            ["azure.batch.pool_id"] = "pool-1",
            ["azure.batch.container_image"] = "ghcr.io/honua/worker:v1"
        };
        foreach (var entry in overrides)
        {
            parameters[entry.Key] = entry.Value;
        }

        return new ExecutionJobRecord
        {
            OperationId = "op-azure-1",
            Status = ExecutionJobStatus.Queued,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                Backend = AzureBatchComputeBackend.BackendIdentifier,
                TargetKind = BatchComputeTargetKind.AzureBatch,
                WorkloadId = "wl-1",
                WorkloadName = "actual-workload",
                Parameters = parameters
            }
        };
    }
}

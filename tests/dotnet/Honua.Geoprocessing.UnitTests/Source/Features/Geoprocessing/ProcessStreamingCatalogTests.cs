// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Authorization.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing;

public sealed class ProcessStreamingCatalogTests
{
    [UnitTest]
    public void ProcessStreamingCatalog_CoversEveryBuiltInProcessExplicitly()
    {
        var builtInIds = new BuiltInProcessCatalog().ListProcesses()
            .Select(p => p.ProcessId)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        var declaredIds = ProcessStreamingCatalog.ListContracts().Keys
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

        declaredIds.Should().Equal(builtInIds,
            "every built-in process must explicitly declare Streaming, BoundedMaterialization, or NonVector");
    }

    [UnitTest]
    public void ProcessStreamingCatalog_BoundedMaterializationEntries_DeclarePositiveLimitsAndReason()
    {
        var bounded = ProcessStreamingCatalog.ListContracts()
            .Where(kv => kv.Value.Mode == ProcessStreamingMode.BoundedMaterialization)
            .ToList();

        bounded.Should().NotBeEmpty();
        foreach (var (processId, contract) in bounded)
        {
            contract.MaxMaterializedFeatures.Should().BeGreaterThan(0, processId);
            contract.MaxMaterializedBytes.Should().BeGreaterThan(0, processId);
            contract.MaterializationReason.Should().NotBeNullOrWhiteSpace(processId);
        }

        ProcessStreamingCatalog.GetContract("analytics.spatial-join-managed").Mode
            .Should().Be(ProcessStreamingMode.BoundedMaterialization);
        ProcessStreamingCatalog.GetContract("transform.attribute-join").Mode
            .Should().Be(ProcessStreamingMode.BoundedMaterialization);
        ProcessStreamingCatalog.GetContract("transform.aggregate").Mode
            .Should().Be(ProcessStreamingMode.BoundedMaterialization);
        ProcessStreamingCatalog.GetContract("transform.attribute-filter").Mode
            .Should().Be(ProcessStreamingMode.Streaming);
        ProcessStreamingCatalog.GetContract("transform.dedup").Mode
            .Should().Be(ProcessStreamingMode.Streaming);
        ProcessStreamingCatalog.GetContract("source.ogc-features").Mode
            .Should().Be(ProcessStreamingMode.Streaming);
        ProcessStreamingCatalog.GetContract("raster.clip").Mode
            .Should().Be(ProcessStreamingMode.NonVector);
    }

    [UnitTest]
    public void BoundedMaterializationGuard_FastFailsOnOversizedDurableReceiptBeforeReadingStorage()
    {
        var oversizedReceipt = new DurableFeatureStream
        {
            JobId = "prod-1",
            Attempt = 1,
            ObjectKey = "gp/outputs/prod-1/a1/features/big.ndjson",
            StoreReference = "store-1",
            Provider = CloudStorageProvider.Local,
            Count = 500,
            Bytes = 1024 * 1024,
            Sha256 = new string('a', 64),
        }.Serialize();

        var options = new GeoprocessingExecutorOptions
        {
            MaxBoundedMaterializationFeatures = 100,
            MaxBoundedMaterializationBytes = 50 * 1024 * 1024,
        };

        var act = () => BoundedMaterializationGuard.EnsureReceiptWithinBounds(
            new BoundedMaterializationRequest
            {
                ProcessId = "transform.aggregate",
                InputLabel = "input",
                InputReference = oversizedReceipt,
                Options = options,
            });

        act.Should().Throw<TransformInputException>()
            .WithMessage("*BoundedMaterialization*transform.aggregate*500 > 100*");
    }

    [UnitTest]
    public async Task BoundedMaterializationExecutor_ExceedingFeatureCap_FailsBeforeProcessing()
    {
        var dataUri = BuildPointCollectionDataUri(count: 6);
        var monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(new GeoprocessingExecutorOptions { MaxBoundedMaterializationFeatures = 3 });

        var executor = new StatisticsSummarizeExecutor(monitor);
        var job = CreateSummarizeJob(dataUri);
        var result = await executor.ExecuteAsync(job, Substitute.For<IJobExecutionContext>(), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().Contain("BoundedMaterialization").And.Contain("statistics.summarize");
    }

    [UnitTest]
    public async Task OverlayExecutorSupport_ReadLayerAsync_RejectsSecondaryDurableStreamBeforeStoreOpen()
    {
        var store = Substitute.For<IGeoprocessingOutputObjectStore>();
        var jobs = Substitute.For<IExecutionJobStore>();
        var staging = new GeoprocessingOutputStagingOptions { Enabled = true, StoreReference = "store-1" };
        var limits = new GeoprocessingStreamingLimits { MaxBoundedMaterializationFeatures = 50, MaxBoundedMaterializationBytes = 4096 };
        var job = CreateSpatialJoinJob(CreateOversizedJoinReceipt());
        var context = new ManagedFeatureStreamContext(
            Substitute.For<IJobExecutionContext>(),
            job,
            new ManagedFeatureStreamServices { Store = store, Jobs = jobs, Options = staging, StreamingLimits = limits });
        var inputs = new StepInputReader(job.Spec.Parameters);

        await FluentActions.Awaiting(() => OverlayExecutorSupport.ReadLayerAsync(
            inputs, "join", 50 * 1024 * 1024, executionContext: context))
            .Should().ThrowAsync<TransformInputException>()
            .WithMessage("*BoundedMaterialization*analytics.spatial-join-managed*");

        await store.DidNotReceive().OpenReadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().GetInfoAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static string BuildPointCollectionDataUri(int count)
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var features = Enumerable.Range(0, count)
            .Select(i => (IFeature)new Feature(
                factory.CreatePoint(new Coordinate(i, i)),
                new AttributesTable { { "grp", "a" }, { "val", i } }))
            .ToArray();
        return FeatureCollectionArtifact.BuildDataUri(
            FeatureCollectionArtifact.WriteFeatureCollection(features, "source.test"));
    }

    private static ExecutionJobRecord CreateSummarizeJob(string dataUri) => new()
    {
        OperationId = "bounded-stat",
        AttemptCount = 1,
        Status = ExecutionJobStatus.Running,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "local",
            WorkloadName = StatisticsSummarizeExecutor.HandledProcessId,
            Parameters = new Dictionary<string, string>
            {
                [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = StatisticsSummarizeExecutor.HandledProcessId,
                ["protocolProcessId"] = StatisticsSummarizeExecutor.HandledProcessId,
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.input"] = dataUri,
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.statistics"] = "val:sum",
            },
        },
    };

    private static string CreateOversizedJoinReceipt() => new DurableFeatureStream
    {
        JobId = "join-prod",
        Attempt = 1,
        ObjectKey = "gp/outputs/join-prod/a1/features/big.ndjson",
        StoreReference = "store-1",
        Provider = CloudStorageProvider.Local,
        Count = 200,
        Bytes = 100_000,
        Sha256 = new string('b', 64),
    }.Serialize();

    private static ExecutionJobRecord CreateSpatialJoinJob(string oversizedJoinReceipt) => new()
    {
        OperationId = "spatial-join-job",
        AttemptCount = 1,
        Status = ExecutionJobStatus.Running,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Audit = new OperationAuditInfo
        {
            RequestedBy = "alice",
            SubmitterSecurityContext = new JobSecurityContext("alice", "tenant-a", []) { OwnerActorId = "alice" },
        },
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "local",
            WorkloadName = ManagedSpatialJoinExecutor.HandledProcessId,
            Parameters = new Dictionary<string, string>
            {
                [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = ManagedSpatialJoinExecutor.HandledProcessId,
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.join"] = oversizedJoinReceipt,
            },
        },
    };
}

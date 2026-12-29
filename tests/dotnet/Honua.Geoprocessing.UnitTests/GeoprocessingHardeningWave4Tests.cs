// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing.Execution;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Geoprocessing.UnitTests;

public sealed class GeoprocessingHardeningWave4Tests
{
    private static readonly GeometryFactory Factory4326 = new(new PrecisionModel(), 4326);

    [UnitTest]
    public async Task PromoteArtifactAsync_RejectsCrossOwnerAndCrossScope()
    {
        var source = BuildWorkspace("src", "owner-a", "scope-1");
        var otherOwner = BuildWorkspace("dst-owner", "owner-b", "scope-1") with { Kind = WorkspaceKind.Persistent };
        var otherScope = BuildWorkspace("dst-scope", "owner-a", "scope-2") with { Kind = WorkspaceKind.Persistent };

        var workspaces = Substitute.For<IWorkspaceStore>();
        workspaces.GetAsync("src", Arg.Any<CancellationToken>()).Returns(source);
        workspaces.GetAsync("dst-owner", Arg.Any<CancellationToken>()).Returns(otherOwner);
        workspaces.GetAsync("dst-scope", Arg.Any<CancellationToken>()).Returns(otherScope);

        var service = new WorkspaceLifecycleService(
            workspaces,
            Substitute.For<IArtifactStore>(),
            Substitute.For<IRetentionPolicyEvaluator>(),
            Options.Create(new WorkspaceOptions()),
            TimeProvider.System,
            NullLogger<WorkspaceLifecycleService>.Instance);

        var ownerResult = await service.PromoteArtifactAsync(new ArtifactPromotionRequest
        {
            ArtifactId = "a1",
            SourceWorkspaceId = "src",
            TargetWorkspaceId = "dst-owner",
        });
        var scopeResult = await service.PromoteArtifactAsync(new ArtifactPromotionRequest
        {
            ArtifactId = "a1",
            SourceWorkspaceId = "src",
            TargetWorkspaceId = "dst-scope",
        });

        ownerResult.Succeeded.Should().BeFalse();
        scopeResult.Succeeded.Should().BeFalse();
    }

    [UnitTest]
    public async Task RoutingJobExecutor_DuplicateCaseInsensitiveInput_FailsCleanly()
    {
        var routing = Substitute.For<IRoutingProvider>();
        routing.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new RoutingProviderCapabilities(SupportsClosestFacility: true));

        var services = new ServiceCollection();
        services.AddSingleton(routing);
        var executor = new RoutingJobExecutor(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            CreateExecutorOptions(),
            Options.Create(new RoutingConfiguration()));

        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        var job = BuildJob(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = RoutingProcessDefinitions.ClosestFacilities,
            [prefix + "cutoff"] = "10",
            [prefix + "CUTOFF"] = "20",
        });

        var result = await executor.ExecuteAsync(job, Substitute.For<IJobExecutionContext>(), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
    }

    [UnitTest]
    public async Task RoutingJobExecutor_PublishFenceLost_ReturnsRetryableFailure()
    {
        var routing = Substitute.For<IRoutingProvider>();
        routing.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new RoutingProviderCapabilities(SupportsClosestFacility: true));
        routing.SolveClosestFacilityAsync(Arg.Any<ClosestFacilitySolveRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ClosestFacilitySolveResult([]));

        var services = new ServiceCollection();
        services.AddSingleton(routing);
        var executor = new RoutingJobExecutor(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            CreateExecutorOptions(),
            Options.Create(new RoutingConfiguration()));

        var point = new Feature(Factory4326.CreatePoint(new Coordinate(-122.4, 37.7)), new AttributesTable());
        var pointsUri = FeatureCollectionArtifact.BuildDataUri(
            FeatureCollectionArtifact.WriteFeatureCollection([point], RoutingProcessDefinitions.ClosestFacilities));
        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        var job = BuildJob(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = RoutingProcessDefinitions.ClosestFacilities,
            [prefix + "incidents"] = pointsUri,
            [prefix + "facilities"] = pointsUri,
        });

        var context = Substitute.For<IJobExecutionContext>();
        context.TryPublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);

        var result = await executor.ExecuteAsync(job, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeTrue();
    }

    private static Workspace BuildWorkspace(
        string id,
        string ownerId,
        string scopeId) => new()
        {
            WorkspaceId = id,
            Kind = WorkspaceKind.Scratch,
            Label = id,
            OwnerId = ownerId,
            ScopeId = scopeId,
            State = WorkspaceLifecycleState.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        };

    private static IOptionsMonitor<GeoprocessingExecutorOptions> CreateExecutorOptions()
    {
        var monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(new GeoprocessingExecutorOptions());
        return monitor;
    }

    private static ExecutionJobRecord BuildJob(Dictionary<string, string> parameters) => new()
    {
        OperationId = "op-gp-w4-" + Guid.NewGuid().ToString("N"),
        Status = ExecutionJobStatus.Running,
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            WorkloadName = RoutingProcessDefinitions.ClosestFacilities,
            TargetKind = BatchComputeTargetKind.LocalProcess,
            Backend = "local",
            Parameters = parameters,
        },
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };
}

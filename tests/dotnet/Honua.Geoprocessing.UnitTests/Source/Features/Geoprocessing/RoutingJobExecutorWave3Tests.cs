// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Geoprocessing.UnitTests;

public sealed class RoutingJobExecutorWave3Tests
{
    private static readonly GeometryFactory Factory4326 = new(new PrecisionModel(), 4326);

    [UnitTest]
    public async Task Route1_RoutingJobExecutor_BudgetExceededException_FailsImmediatelyAsNonRetryable()
    {
        var routing = Substitute.For<IRoutingProvider>();
        routing.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new RoutingProviderCapabilities(SupportsClosestFacility: true));
        routing.SolveClosestFacilityAsync(Arg.Any<ClosestFacilitySolveRequest>(), Arg.Any<CancellationToken>())
            .Returns<ClosestFacilitySolveResult>(_ => throw new RoutingSolveBudgetExceededException(
                "Closest facility would solve 1000000 pairs, which exceeds the maximum of 10000."));

        var scopeFactory = CreateScopeFactory(routing);
        var executor = new RoutingJobExecutor(
            scopeFactory,
            CreateExecutorOptions(),
            Options.Create(new RoutingConfiguration()));

        var job = BuildClosestFacilityJob();
        var context = Substitute.For<IJobExecutionContext>();

        var result = await executor.ExecuteAsync(job, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().Contain("1000000");
    }

    [UnitTest]
    public async Task Route3_RoutingJobExecutor_ExceedingLimitsOptionsMaxVerticesPerGeometry_RejectsBeforeSolve()
    {
        var routing = Substitute.For<IRoutingProvider>();
        routing.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new RoutingProviderCapabilities(SupportsClosestFacility: true)
            {
                SupportedBarrierKinds = [RouteBarrierKind.Polygon],
            });

        var scopeFactory = CreateScopeFactory(routing);
        var executor = new RoutingJobExecutor(
            scopeFactory,
            CreateExecutorOptions(),
            Options.Create(new RoutingConfiguration { MaxVerticesPerBarrier = 50_000 }),
            Options.Create(new LimitsOptions { Geometry = new GeometryLimits { MaxVerticesPerGeometry = 10 } }));

        var job = BuildClosestFacilityJob(polygonBarriers: [CreatePolygonFeature(vertexCount: 15)]);
        var context = Substitute.For<IJobExecutionContext>();

        var result = await executor.ExecuteAsync(job, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().Contain("vertex count exceeds the maximum of 10");
        await routing.DidNotReceive().SolveClosestFacilityAsync(
            Arg.Any<ClosestFacilitySolveRequest>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Route3_RoutingJobExecutor_ExceedingRoutingConfigurationTotalVerticesAndParts_RejectsBeforeSolve()
    {
        var routing = Substitute.For<IRoutingProvider>();
        routing.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new RoutingProviderCapabilities(SupportsClosestFacility: true)
            {
                SupportedBarrierKinds = [RouteBarrierKind.Polygon],
            });

        var scopeFactory = CreateScopeFactory(routing);
        var totalCapExecutor = new RoutingJobExecutor(
            scopeFactory,
            CreateExecutorOptions(),
            Options.Create(new RoutingConfiguration
            {
                MaxVerticesPerBarrier = 10,
                MaxTotalBarrierVertices = 12,
                MaxPartsPerBarrier = 5,
            }));

        var twoBarriersJob = BuildClosestFacilityJob(
            polygonBarriers: [CreatePolygonFeature(vertexCount: 8), CreatePolygonFeature(vertexCount: 8)]);
        var context = Substitute.For<IJobExecutionContext>();

        var totalResult = await totalCapExecutor.ExecuteAsync(twoBarriersJob, context, CancellationToken.None);

        totalResult.Status.Should().Be(ExecutionJobStatus.Failed);
        totalResult.IsRetryable.Should().BeFalse();
        totalResult.ErrorMessage.Should().Contain("Total barrier vertex count exceeds the maximum of 12");

        var partCapExecutor = new RoutingJobExecutor(
            scopeFactory,
            CreateExecutorOptions(),
            Options.Create(new RoutingConfiguration
            {
                MaxVerticesPerBarrier = 100,
                MaxTotalBarrierVertices = 100,
                MaxPartsPerBarrier = 1,
            }));
        var multiRingJob = BuildClosestFacilityJob(polygonBarriers: [CreatePolygonWithHoleFeature()]);

        var partResult = await partCapExecutor.ExecuteAsync(multiRingJob, context, CancellationToken.None);

        partResult.Status.Should().Be(ExecutionJobStatus.Failed);
        partResult.IsRetryable.Should().BeFalse();
        partResult.ErrorMessage.Should().Contain("part/ring count exceeds the maximum of 1");
        await routing.DidNotReceive().SolveClosestFacilityAsync(
            Arg.Any<ClosestFacilitySolveRequest>(),
            Arg.Any<CancellationToken>());
    }

    private static StubServiceScopeFactory CreateScopeFactory(IRoutingProvider routing)
    {
        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IRoutingProvider)).Returns(routing);
        return new StubServiceScopeFactory(serviceProvider);
    }

    private sealed class StubServiceScopeFactory(IServiceProvider serviceProvider) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new StubServiceScope(serviceProvider);
    }

    private sealed class StubServiceScope(IServiceProvider serviceProvider) : IServiceScope
    {
        public IServiceProvider ServiceProvider => serviceProvider;

        public void Dispose()
        {
        }
    }

    private static IOptionsMonitor<GeoprocessingExecutorOptions> CreateExecutorOptions()
    {
        var monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(new GeoprocessingExecutorOptions());
        return monitor;
    }

    private static ExecutionJobRecord BuildClosestFacilityJob(IReadOnlyList<IFeature>? polygonBarriers = null)
    {
        var pointFeature = new Feature(Factory4326.CreatePoint(new Coordinate(-122.4, 37.7)), new AttributesTable());
        var pointsUri = FeatureCollectionArtifact.BuildDataUri(
            FeatureCollectionArtifact.WriteFeatureCollection([pointFeature], RoutingProcessDefinitions.ClosestFacilities));

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = RoutingProcessDefinitions.ClosestFacilities,
            [$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.incidents"] = pointsUri,
            [$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.facilities"] = pointsUri,
        };

        if (polygonBarriers is not null)
        {
            parameters[$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.polygon_barriers"] =
                FeatureCollectionArtifact.BuildDataUri(
                    FeatureCollectionArtifact.WriteFeatureCollection(polygonBarriers, RoutingProcessDefinitions.ClosestFacilities));
        }

        return new ExecutionJobRecord
        {
            OperationId = "op-routing-wave3-" + Guid.NewGuid().ToString("N"),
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

    private static Feature CreatePolygonFeature(int vertexCount)
    {
        var coords = new Coordinate[vertexCount];
        for (var i = 0; i < vertexCount - 1; i++)
        {
            var angle = 2.0 * Math.PI * i / (vertexCount - 1);
            coords[i] = new Coordinate(Math.Cos(angle), Math.Sin(angle));
        }

        coords[^1] = coords[0].Copy();
        return new Feature(Factory4326.CreatePolygon(coords), new AttributesTable());
    }

    private static Feature CreatePolygonWithHoleFeature()
    {
        var shell = Factory4326.CreateLinearRing(
        [
            new Coordinate(0, 0),
            new Coordinate(10, 0),
            new Coordinate(10, 10),
            new Coordinate(0, 10),
            new Coordinate(0, 0),
        ]);
        var hole = Factory4326.CreateLinearRing(
        [
            new Coordinate(2, 2),
            new Coordinate(4, 2),
            new Coordinate(4, 4),
            new Coordinate(2, 4),
            new Coordinate(2, 2),
        ]);
        return new Feature(Factory4326.CreatePolygon(shell, [hole]), new AttributesTable());
    }
}

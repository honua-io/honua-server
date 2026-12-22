// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class SpatialExecutorBudgetTests : ManagedExecutorTestBase
{
    [UnitTest]
    public void HotSpot_BuildIndex_UsesUnexpandedPointEnvelopes()
    {
        var points = new List<ManagedHotSpotExecutor.MaterializedPoint>
        {
            new(Feature(Point(0, 0), ("v", 1)), 0, 0, 1),
            new(Feature(Point(15, 0), ("v", 2)), 15, 0, 2),
        };

        var index = ManagedHotSpotExecutor.BuildIndex(points, CancellationToken.None);
        var budget = new SpatialJoinSupport.MatchBudget(limit: 1_000_000, candidateLimit: 1);

        var (valueSum, count) = ManagedHotSpotExecutor.SumNeighbours(index, points, origin: 0, distanceBand: 10, budget);

        count.Should().Be(1);
        valueSum.Should().Be(1);
    }

    [UnitTest]
    public void HotSpot_SumNeighbours_HonorsBudgetAndCancellation()
    {
        var points = Enumerable.Range(0, 5)
            .Select(i => new ManagedHotSpotExecutor.MaterializedPoint(Feature(Point(i * 0.1, 0), ("v", 1)), i * 0.1, 0, 1))
            .ToList();
        var index = ManagedHotSpotExecutor.BuildIndex(points, CancellationToken.None);

        var budget = new SpatialJoinSupport.MatchBudget(limit: 1_000_000, candidateLimit: 2);
        var actBudget = () => ManagedHotSpotExecutor.SumNeighbours(index, points, origin: 0, distanceBand: 10, budget);
        actBudget.Should().Throw<TransformInputException>().WithMessage("*candidate budget*");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var actCancel = () => ManagedHotSpotExecutor.SumNeighbours(index, points, origin: 0, distanceBand: 10, cancellationToken: cts.Token);
        actCancel.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public void Cluster_BuildIndex_UsesUnexpandedPointEnvelopes()
    {
        var points = new List<ManagedClusterExecutor.MaterializedPoint>
        {
            new(Feature(Point(0, 0)), 0, 0),
            new(Feature(Point(15, 0)), 15, 0),
        };

        var index = ManagedClusterExecutor.BuildIndex(points, CancellationToken.None);
        var budget = new SpatialJoinSupport.MatchBudget(limit: 1_000_000, candidateLimit: 1);

        var neighbors = ManagedClusterExecutor.QueryNeighbors(index, points, origin: 0, eps: 10, budget);

        neighbors.Should().ContainSingle().Which.Should().Be(0);
    }

    [UnitTest]
    public void Cluster_QueryNeighbors_HonorsBudgetAndCancellation()
    {
        var points = Enumerable.Range(0, 5)
            .Select(i => new ManagedClusterExecutor.MaterializedPoint(Feature(Point(i * 0.1, 0)), i * 0.1, 0))
            .ToList();
        var index = ManagedClusterExecutor.BuildIndex(points, CancellationToken.None);

        var budget = new SpatialJoinSupport.MatchBudget(limit: 1_000_000, candidateLimit: 2);
        var actBudget = () => ManagedClusterExecutor.QueryNeighbors(index, points, origin: 0, eps: 10, budget);
        actBudget.Should().Throw<TransformInputException>().WithMessage("*candidate budget*");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var actCancel = () => ManagedClusterExecutor.QueryNeighbors(index, points, origin: 0, eps: 10, cancellationToken: cts.Token);
        actCancel.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public void SpatialJoin_Summarize_HonorsBudgetAndCancellation()
    {
        var target = Feature(Box(0, 0, 10, 10));
        var joins = Enumerable.Range(0, 5)
            .Select(_ => Feature(Box(1, 1, 2, 2)))
            .ToList();
        var index = SpatialJoinSupport.BuildIndex(joins, CancellationToken.None);

        var budget = new SpatialJoinSupport.MatchBudget(limit: 1_000_000, candidateLimit: 2);
        var actBudget = () => ManagedSpatialJoinExecutor.Summarize(
            target,
            index,
            SpatialJoinPredicate.Intersects,
            [],
            budget);
        actBudget.Should().Throw<TransformInputException>().WithMessage("*candidate budget*");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var actCancel = () => ManagedSpatialJoinExecutor.Summarize(
            target,
            index,
            SpatialJoinPredicate.Intersects,
            [],
            cancellationToken: cts.Token);
        actCancel.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public async Task SpatialJoin_ExceedingMaxTopologyWork_FailsBeforeJoining()
    {
        var input = BuildUri(Feature(Box(0, 0, 10, 10)), Feature(Box(20, 20, 30, 30)));
        var join = BuildUri(Feature(Box(0, 0, 5, 5)));
        var options = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        options.CurrentValue.Returns(new GeoprocessingExecutorOptions
        {
            MaxArtifactBytes = 50L * 1024L * 1024L,
            ResultRetention = TimeSpan.FromDays(7),
            MaxTopologyWork = 10,
        });

        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-test");
        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        var record = new ExecutionJobRecord
        {
            OperationId = "op-test",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:test",
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = ManagedSpatialJoinExecutor.HandledProcessId,
                    ["protocolProcessId"] = ManagedSpatialJoinExecutor.HandledProcessId,
                    [prefix + "input"] = input,
                    [prefix + "join"] = join,
                },
            },
        };

        var result = await new ManagedSpatialJoinExecutor(options).ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("MaxTopologyWork");
    }

    [UnitTest]
    public void OverlaySplit_SplitByFeatures_HonorsBudgetAndCancellation()
    {
        var source = new FeatureCollection();
        for (var i = 0; i < 5; i++)
        {
            source.Add(Feature(Box(0, 0, 10, 10)));
        }

        var split = new FeatureCollection { Feature(Box(0, 0, 5, 5), ("zone", "a")) };
        var budget = new SpatialJoinSupport.MatchBudget(limit: 1_000_000, candidateLimit: 2);

        var actBudget = () => OverlaySplitExecutor.SplitByFeatures(
            source,
            split,
            "zone",
            CancellationToken.None,
            budget);
        actBudget.Should().Throw<TransformInputException>().WithMessage("*candidate budget*");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var actCancel = () => OverlaySplitExecutor.SplitByFeatures(source, split, "zone", cts.Token);
        actCancel.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public void OverlayUnion_AddInputPieces_HonorsBudgetAndCancellation()
    {
        var inputFeature = Feature(Box(0, 0, 10, 10));
        var overlays = new FeatureCollection();
        for (var i = 0; i < 5; i++)
        {
            overlays.Add(Feature(Box(1, 1, 5, 5)));
        }

        var index = SpatialJoinSupport.BuildIndex(overlays, CancellationToken.None);
        var union = OverlayExecutorSupport.UnionGeometry(overlays);
        var budget = new SpatialJoinSupport.MatchBudget(limit: 1_000_000, candidateLimit: 2);
        var side = new OverlayUnionExecutor.OverlaySide(index, union, new Dictionary<string, string>(StringComparer.Ordinal), budget);

        var actBudget = () => OverlayUnionExecutor.AddInputPieces([], inputFeature, side, CancellationToken.None);
        actBudget.Should().Throw<TransformInputException>().WithMessage("*candidate budget*");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var actCancel = () => OverlayUnionExecutor.AddInputPieces([], inputFeature, side, cts.Token);
        actCancel.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public async Task ProximityNear_PlanarIndex_FindsNearestAndHonorsCancellation()
    {
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(32610);
        var nearLayer = new FeatureCollection();
        for (var i = 0; i < 200; i++)
        {
            nearLayer.Add(Feature(factory.CreatePoint(new Coordinate(i * 10, 0)), ("OID", (long)i)));
        }

        var inputs = new StepInputReader(new Dictionary<string, string>(StringComparer.Ordinal) { ["nearIdField"] = "OID" });
        var search = await ProximityNearSupport.NearSearch.CreateAsync(
            new ProximityNearSupport.NearSearchRequest { NearLayer = nearLayer, Inputs = inputs },
            CancellationToken.None);

        search.IsOnGround.Should().BeFalse();
        var result = search.FindNearest(factory.CreatePoint(new Coordinate(123, 0)));
        result.Found.Should().BeTrue();
        result.NearFid.Should().Be(12);
        result.NearDist.Should().BeApproximately(3.0, 1e-6);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var actCancel = () => search.FindNearest(factory.CreatePoint(new Coordinate(123, 0)), cts.Token);
        actCancel.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public async Task ProximityNear_EmptyNearLayer_ReturnsNotFound()
    {
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(32610);
        var inputs = new StepInputReader(new Dictionary<string, string>(StringComparer.Ordinal));
        var search = await ProximityNearSupport.NearSearch.CreateAsync(
            new ProximityNearSupport.NearSearchRequest { NearLayer = new FeatureCollection(), Inputs = inputs },
            CancellationToken.None);

        var result = search.FindNearest(factory.CreatePoint(new Coordinate(0, 0)));
        result.Found.Should().BeFalse();
        result.NearFid.Should().Be(ProximityNearSupport.NoNeighbourFid);
    }

    private static Geometry Box(double minX, double minY, double maxX, double maxY)
        => NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory().ToGeometry(new Envelope(minX, maxX, minY, maxY));
}

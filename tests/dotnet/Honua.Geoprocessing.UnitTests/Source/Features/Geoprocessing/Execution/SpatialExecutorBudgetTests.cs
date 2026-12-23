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

        var index = SpatialCandidateBudget.BuildPointIndex(points, static point => (point.X, point.Y), CancellationToken.None);
        var budget = new SpatialCandidateBudget(ManagedHotSpotExecutor.HandledProcessId, limit: 1);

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
        var index = SpatialCandidateBudget.BuildPointIndex(points, static point => (point.X, point.Y), CancellationToken.None);

        var budget = new SpatialCandidateBudget(ManagedHotSpotExecutor.HandledProcessId, limit: 2);
        var actBudget = () => ManagedHotSpotExecutor.SumNeighbours(index, points, origin: 0, distanceBand: 10, budget);
        actBudget.Should().Throw<TransformInputException>()
            .WithMessage($"*{ManagedHotSpotExecutor.HandledProcessId}*candidate budget*");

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

        var index = SpatialCandidateBudget.BuildPointIndex(points, static point => (point.X, point.Y), CancellationToken.None);
        var budget = new SpatialCandidateBudget(ManagedClusterExecutor.HandledProcessId, limit: 1);

        var neighbors = ManagedClusterExecutor.QueryNeighbors(
            new ManagedClusterExecutor.NeighborQueryContext(
                new ManagedClusterExecutor.PointIndex(index, points),
                Eps: 10,
                budget),
            origin: 0);

        neighbors.Should().ContainSingle().Which.Should().Be(0);
    }

    [UnitTest]
    public void Cluster_QueryNeighbors_HonorsBudgetAndCancellation()
    {
        var points = Enumerable.Range(0, 5)
            .Select(i => new ManagedClusterExecutor.MaterializedPoint(Feature(Point(i * 0.1, 0)), i * 0.1, 0))
            .ToList();
        var index = SpatialCandidateBudget.BuildPointIndex(points, static point => (point.X, point.Y), CancellationToken.None);

        var budget = new SpatialCandidateBudget(ManagedClusterExecutor.HandledProcessId, limit: 2);
        var actBudget = () => ManagedClusterExecutor.QueryNeighbors(
            new ManagedClusterExecutor.NeighborQueryContext(
                new ManagedClusterExecutor.PointIndex(index, points),
                Eps: 10,
                budget),
            origin: 0);
        actBudget.Should().Throw<TransformInputException>()
            .WithMessage($"*{ManagedClusterExecutor.HandledProcessId}*candidate budget*");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var actCancel = () => ManagedClusterExecutor.QueryNeighbors(
            new ManagedClusterExecutor.NeighborQueryContext(
                new ManagedClusterExecutor.PointIndex(index, points),
                Eps: 10),
            origin: 0,
            cancellationToken: cts.Token);
        actCancel.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public void SpatialJoin_Summarize_HonorsBudgetAndCancellation()
    {
        var target = Feature(Box(0, 0, 10));
        var joins = Enumerable.Range(0, 5)
            .Select(_ => Feature(Box(1, 1, 1)))
            .ToList();
        var index = SpatialJoinSupport.BuildIndex(joins, CancellationToken.None);

        var budget = new SpatialCandidateBudget(ManagedSpatialJoinExecutor.HandledProcessId, limit: 2);
        var actBudget = () => ManagedSpatialJoinExecutor.Summarize(
            target,
            new ManagedSpatialJoinExecutor.SummarizeContext(
                new ManagedSpatialJoinExecutor.JoinIndex(index, budget),
                SpatialJoinPredicate.Intersects,
                []));
        actBudget.Should().Throw<TransformInputException>()
            .WithMessage($"*{ManagedSpatialJoinExecutor.HandledProcessId}*candidate budget*");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var actCancel = () => ManagedSpatialJoinExecutor.Summarize(
            target,
            new ManagedSpatialJoinExecutor.SummarizeContext(
                new ManagedSpatialJoinExecutor.JoinIndex(index),
                SpatialJoinPredicate.Intersects,
                []),
            cancellationToken: cts.Token);
        actCancel.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public async Task SpatialJoin_ExceedingMaxTopologyWork_FailsBeforeJoining()
    {
        var input = BuildUri(Feature(Box(0, 0, 10)), Feature(Box(20, 20, 10)));
        var join = BuildUri(Feature(Box(0, 0, 5)));
        var options = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        options.CurrentValue.Returns(new GeoprocessingExecutorOptions
        {
            MaxArtifactBytes = 50L * 1024L * 1024L,
            ResultRetention = TimeSpan.FromDays(7),
            MaxTopologyWork = 10,
        });

        var record = BuildSpatialJoinRecord(input, join);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-test");

        var result = await new ManagedSpatialJoinExecutor(options).ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("MaxTopologyWork");
    }

    private static ExecutionJobRecord BuildSpatialJoinRecord(string input, string join)
    {
        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        return new ExecutionJobRecord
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
    }

    [UnitTest]
    public void OverlaySplit_SplitByFeatures_HonorsBudgetAndCancellation()
    {
        var source = new FeatureCollection();
        for (var i = 0; i < 5; i++)
        {
            source.Add(Feature(Box(0, 0, 10)));
        }

        var split = new FeatureCollection { Feature(Box(0, 0, 5), ("zone", "a")) };
        var budget = new SpatialCandidateBudget(OverlaySplitExecutor.HandledProcessId, limit: 2);

        var actBudget = () => OverlaySplitExecutor.SplitByFeatures(
            new OverlaySplitExecutor.SplitRequest(source, split, "zone"),
            budget,
            CancellationToken.None);
        actBudget.Should().Throw<TransformInputException>()
            .WithMessage($"*{OverlaySplitExecutor.HandledProcessId}*candidate budget*");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var actCancel = () => OverlaySplitExecutor.SplitByFeatures(
            new OverlaySplitExecutor.SplitRequest(source, split, "zone"),
            budget: null,
            cts.Token);
        actCancel.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public void OverlaySplit_SplitByFeatures_PreservesSourceOrderWithinZone()
    {
        var expectedIds = new[] { 9, 2, 7, 1, 5, 8, 3, 6, 4, 0 };
        var source = new FeatureCollection();
        foreach (var id in expectedIds)
        {
            source.Add(Feature(Box(id * 0.5, 0, 1), ("id", id)));
        }

        var split = new FeatureCollection { Feature(Box(-1, -1, 11), ("zone", "all")) };
        var output = OverlaySplitExecutor.SplitByFeatures(
            new OverlaySplitExecutor.SplitRequest(source, split, "zone"),
            new SpatialCandidateBudget(OverlaySplitExecutor.HandledProcessId, limit: expectedIds.Length),
            CancellationToken.None);

        output.Select(f => f.Attributes.GetOptionalValue("id")).Should().Equal(expectedIds.Cast<object>());
    }

    [UnitTest]
    public void OverlayUnion_AddInputPieces_HonorsBudgetAndCancellation()
    {
        var inputFeature = Feature(Box(0, 0, 10));
        var overlays = new FeatureCollection();
        for (var i = 0; i < 5; i++)
        {
            overlays.Add(Feature(Box(1, 1, 4)));
        }

        var index = SpatialCandidateBudget.BuildIndexedOrdinals(overlays, CancellationToken.None);
        var union = OverlayExecutorSupport.UnionGeometry(overlays);
        var budget = new SpatialCandidateBudget(OverlayUnionExecutor.HandledProcessId, limit: 2);
        var side = new OverlayUnionExecutor.OverlaySide(
            new OverlayUnionExecutor.IndexedLayer(overlays, index, budget),
            union,
            new Dictionary<string, string>(StringComparer.Ordinal));

        var actBudget = () => OverlayUnionExecutor.AddInputPieces([], inputFeature, side, CancellationToken.None);
        actBudget.Should().Throw<TransformInputException>()
            .WithMessage($"*{OverlayUnionExecutor.HandledProcessId}*candidate budget*");

        var cancelSide = side with
        {
            Indexed = side.Indexed with { Budget = new SpatialCandidateBudget(OverlayUnionExecutor.HandledProcessId) },
        };
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var actCancel = () => OverlayUnionExecutor.AddInputPieces([], inputFeature, cancelSide, cts.Token);
        actCancel.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public void OverlayUnion_AddInputPieces_PreservesOverlayOrder()
    {
        var expectedIds = new[] { 9, 2, 7, 1, 5, 8, 3, 6, 4, 0 };
        var inputFeature = Feature(Box(-1, -1, 11));
        var overlays = new FeatureCollection();
        foreach (var id in expectedIds)
        {
            overlays.Add(Feature(Box(id * 0.5, 0, 5), ("id", id)));
        }

        var index = SpatialCandidateBudget.BuildIndexedOrdinals(overlays, CancellationToken.None);
        var union = OverlayExecutorSupport.UnionGeometry(overlays);
        var fieldNames = new Dictionary<string, string>(StringComparer.Ordinal) { ["id"] = "OVERLAY_id" };
        var side = new OverlayUnionExecutor.OverlaySide(
            new OverlayUnionExecutor.IndexedLayer(
                overlays,
                index,
                new SpatialCandidateBudget(OverlayUnionExecutor.HandledProcessId, limit: expectedIds.Length)),
            union,
            fieldNames);
        var output = new List<IFeature>();

        OverlayUnionExecutor.AddInputPieces(output, inputFeature, side, CancellationToken.None);

        output.Where(f => f.Attributes.Exists("OVERLAY_id"))
            .Select(f => f.Attributes.GetOptionalValue("OVERLAY_id"))
            .Should().Equal(expectedIds.Cast<object>());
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

    private static Geometry Box(double minX, double minY, double size)
        => NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory().ToGeometry(new Envelope(minX, minX + size, minY, minY + size));
}

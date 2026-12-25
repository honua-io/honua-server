// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class ManagedSpatialJoinExecutorTests : ManagedExecutorTestBase
{
    [UnitTest]
    public async Task Aggregate_CountsAndSumsMatchedJoinFeaturesPerTarget()
    {
        var executor = new ManagedSpatialJoinExecutor(Options());

        // Two target zones: zone A (0..10) and zone B (20..30).
        var target = BuildUri(
            Feature(BuildBox(0, 0, 10, 10), ("zone", "A")),
            Feature(BuildBox(20, 20, 30, 30), ("zone", "B")));

        // Three join points carrying a numeric 'pop' field. Two fall in zone A,
        // one in zone B.
        var join = BuildUri(
            Feature(Point(1, 1), ("pop", 10)),
            Feature(Point(2, 2), ("pop", 30)),
            Feature(Point(25, 25), ("pop", 5)));

        var (status, uri) = await RunAsync(
            executor,
            ManagedSpatialJoinExecutor.HandledProcessId,
            ("input", target),
            ("join", join),
            ("predicate", "intersects"),
            ("statistics", "pop:sum;pop:mean"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2, "every target is preserved one-to-one");

        var zoneA = features.Single(f => Equals(f.Attributes.GetOptionalValue("zone"), "A"));
        ToLong(zoneA.Attributes.GetOptionalValue("JOIN_COUNT")).Should().Be(2);
        ToDouble(zoneA.Attributes.GetOptionalValue("SUM_pop")).Should().BeApproximately(40, 1e-6);
        ToDouble(zoneA.Attributes.GetOptionalValue("MEAN_pop")).Should().BeApproximately(20, 1e-6);

        var zoneB = features.Single(f => Equals(f.Attributes.GetOptionalValue("zone"), "B"));
        ToLong(zoneB.Attributes.GetOptionalValue("JOIN_COUNT")).Should().Be(1);
        ToDouble(zoneB.Attributes.GetOptionalValue("SUM_pop")).Should().BeApproximately(5, 1e-6);
    }

    [UnitTest]
    public async Task Aggregate_ZeroMatchTarget_PreservedWithCountZeroAndNullStat()
    {
        var executor = new ManagedSpatialJoinExecutor(Options());

        var target = BuildUri(Feature(BuildBox(0, 0, 10, 10), ("zone", "lonely")));
        // Join feature is far outside the target — no match.
        var join = BuildUri(Feature(Point(100, 100), ("pop", 99)));

        var (status, uri) = await RunAsync(
            executor,
            ManagedSpatialJoinExecutor.HandledProcessId,
            ("input", target),
            ("join", join),
            ("statistics", "pop:sum"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(1, "zero-match targets are still emitted");
        ToLong(features[0].Attributes.GetOptionalValue("JOIN_COUNT")).Should().Be(0);
        features[0].Attributes.GetOptionalValue("SUM_pop").Should().BeNull();
    }

    [UnitTest]
    public async Task Predicate_Contains_PointInPolygonMatchesContainingJoin()
    {
        var executor = new ManagedSpatialJoinExecutor(Options());

        // Target is a point; join is the polygon that contains it.
        var target = BuildUri(Feature(Point(5, 5), ("id", 1)));
        var join = BuildUri(Feature(BuildBox(0, 0, 10, 10), ("pop", 7)));

        var (status, uri) = await RunAsync(
            executor,
            ManagedSpatialJoinExecutor.HandledProcessId,
            ("input", target),
            ("join", join),
            ("predicate", "contains"),
            ("statistics", "pop:max"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        ToLong(features[0].Attributes.GetOptionalValue("JOIN_COUNT")).Should().Be(1);
        ToDouble(features[0].Attributes.GetOptionalValue("MAX_pop")).Should().BeApproximately(7, 1e-6);
    }

    [UnitTheory]
    [InlineData("intersects", 1L)]
    [InlineData("contains", 1L)]
    [InlineData("within", 0L)]
    public async Task Predicate_AllRelations_PointTargetInsidePolygonJoin_MatchesJoinSubjectContract(
        string predicate, long expectedCount)
    {
        var executor = new ManagedSpatialJoinExecutor(Options());
        var target = BuildUri(Feature(Point(5, 5), ("id", 1)));
        var join = BuildUri(Feature(BuildBox(0, 0, 10, 10), ("pop", 7)));

        var (status, uri) = await RunAsync(
            executor,
            ManagedSpatialJoinExecutor.HandledProcessId,
            ("input", target),
            ("join", join),
            ("predicate", predicate));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ToLong(ReadFeatures(uri!).Single().Attributes.GetOptionalValue("JOIN_COUNT")).Should().Be(expectedCount);
    }

    [UnitTheory]
    [InlineData("intersects", 1L)]
    [InlineData("contains", 0L)]
    [InlineData("within", 1L)]
    public async Task Predicate_AllRelations_PolygonTargetContainingPointJoin_MatchesJoinSubjectContract(
        string predicate, long expectedCount)
    {
        var executor = new ManagedSpatialJoinExecutor(Options());
        var target = BuildUri(Feature(BuildBox(0, 0, 10, 10), ("id", 1)));
        var join = BuildUri(Feature(Point(5, 5), ("pop", 7)));

        var (status, uri) = await RunAsync(
            executor,
            ManagedSpatialJoinExecutor.HandledProcessId,
            ("input", target),
            ("join", join),
            ("predicate", predicate));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ToLong(ReadFeatures(uri!).Single().Attributes.GetOptionalValue("JOIN_COUNT")).Should().Be(expectedCount);
    }

    [UnitTest]
    public async Task MissingJoin_FailsCleanly()
    {
        var executor = new ManagedSpatialJoinExecutor(Options());
        var (status, _) = await RunAsync(
            executor,
            ManagedSpatialJoinExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(1, 1)))));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task UnsupportedPredicate_FailsCleanly()
    {
        var executor = new ManagedSpatialJoinExecutor(Options());
        var (status, _) = await RunAsync(
            executor,
            ManagedSpatialJoinExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(1, 1)))),
            ("join", BuildUri(Feature(BuildBox(0, 0, 10, 10)))),
            ("predicate", "dwithin"));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task UnsupportedStatistic_FailsCleanly()
    {
        var executor = new ManagedSpatialJoinExecutor(Options());
        var (status, _) = await RunAsync(
            executor,
            ManagedSpatialJoinExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(1, 1)))),
            ("join", BuildUri(Feature(BuildBox(0, 0, 10, 10), ("pop", 1)))),
            ("statistics", "pop:median"));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    private static long ToLong(object? value) => Convert.ToInt64(value, CultureInfo.InvariantCulture);

    private static double ToDouble(object? value) => Convert.ToDouble(value, CultureInfo.InvariantCulture);

    private static Polygon BuildBox(double minX, double minY, double maxX, double maxY)
    {
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(4326);
        return factory.CreatePolygon(new[]
        {
            new Coordinate(minX, minY),
            new Coordinate(maxX, minY),
            new Coordinate(maxX, maxY),
            new Coordinate(minX, maxY),
            new Coordinate(minX, minY),
        });
    }
}

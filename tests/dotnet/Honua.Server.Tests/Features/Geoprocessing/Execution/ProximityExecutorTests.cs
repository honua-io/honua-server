// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Shared.Services;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NSubstitute;
using static Honua.Server.Tests.Features.Geoprocessing.Execution.ManagedExecutorTestHarness;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class ProximityExecutorTests
{
    private static double Dist(IFeature f) => Convert.ToDouble(f.Attributes.GetOptionalValue("NEAR_DIST"), CultureInfo.InvariantCulture);

    private static long Fid(IFeature f, string key) => Convert.ToInt64(f.Attributes.GetOptionalValue(key), CultureInfo.InvariantCulture);

    private static double GroundMeters((double Lon, double Lat) from, (double Lon, double Lat) to)
        => GeodesicGeometryOperations.ComputeEllipsoidalDistanceMeters(from.Lat, from.Lon, to.Lat, to.Lon);

    private static Point ProjectedPoint(double x, double y)
        => NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(UtmZone10North).CreatePoint(new Coordinate(x, y));

    private static string InProjectedCrs(params IFeature[] features)
        => FeatureCollectionArtifact.BuildDataUri(FeatureCollectionArtifact.WriteFeatureCollection(features, "source.test"));

    private const int UtmZone10North = 32610;

    [UnitTest]
    public async Task Near_AppendsNearestFidAndDistance()
    {
        var input = Uri(Feature(Point(0, 0), ("id", 1)));
        var near = Uri(Feature(Point(5, 0)), Feature(Point(0, 3)));

        var (status, uri) = await RunAsync(
            new ProximityNearExecutor(Options()),
            ProximityNearExecutor.HandledProcessId,
            ("input", input),
            ("near", near));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().ContainSingle();
        Fid(features[0], "NEAR_FID").Should().Be(1, "the closer candidate is ordinal 1");
        Dist(features[0]).Should().BeApproximately(GroundMeters((0, 0), (0, 3)), 1, "WGS 84 distances are metres on the ellipsoid");
    }

    [UnitTest]
    public async Task Near_NoNeighbourWithinRadius_EmitsSentinel()
    {
        var input = Uri(Feature(Point(0, 0)));
        var near = Uri(Feature(Point(100, 100)));

        var (status, uri) = await RunAsync(
            new ProximityNearExecutor(Options()),
            ProximityNearExecutor.HandledProcessId,
            ("input", input),
            ("near", near),
            ("searchRadius", "10"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        Fid(features[0], "NEAR_FID").Should().Be(-1);
        Dist(features[0]).Should().Be(-1);
    }

    [UnitTest]
    public async Task Near_UsesNearIdFieldWhenSupplied()
    {
        var input = Uri(Feature(Point(0, 0)));
        var near = Uri(Feature(Point(1, 0), ("OID", 7L)));

        var (status, uri) = await RunAsync(
            new ProximityNearExecutor(Options()),
            ProximityNearExecutor.HandledProcessId,
            ("input", input),
            ("near", near),
            ("nearIdField", "OID"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        Fid(ReadFeatures(uri!)[0], "NEAR_FID").Should().Be(7);
    }

    [UnitTest]
    public async Task Near_GeographicInput_RanksByGroundDistanceInMetres()
    {
        var input = Uri(Feature(Point(0, 45)));
        var near = Uri(Feature(Point(0.9, 45)), Feature(Point(0, 45.8)));

        var (status, uri) = await RunAsync(
            new ProximityNearExecutor(Options()),
            ProximityNearExecutor.HandledProcessId,
            ("input", input),
            ("near", near));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var feature = ReadFeatures(uri!).Should().ContainSingle().Subject;
        Fid(feature, "NEAR_FID").Should().Be(0, "0.9 degrees east at 45N is about 71 km, nearer than 0.8 degrees north at about 89 km");
        Dist(feature).Should().BeApproximately(70_900, 709);
    }

    [UnitTest]
    public async Task Near_GeographicInput_ReadsSearchRadiusInMetres()
    {
        var input = Uri(Feature(Point(0, 45)));
        var near = Uri(Feature(Point(0.9, 45)));

        var (status, uri) = await RunAsync(
            new ProximityNearExecutor(Options()),
            ProximityNearExecutor.HandledProcessId,
            ("input", input),
            ("near", near),
            ("searchRadius", "50000"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        Fid(ReadFeatures(uri!).Should().ContainSingle().Subject, "NEAR_FID").Should().Be(-1, "the neighbour is about 71 km away, beyond 50 km");
    }

    [UnitTest]
    public async Task Near_ProjectedInput_ReportsPlanarCrsUnits()
    {
        var input = InProjectedCrs(Feature(ProjectedPoint(500_000, 4_000_000)));
        var near = InProjectedCrs(Feature(ProjectedPoint(500_300, 4_000_400)));

        var (status, uri) = await RunAsync(
            new ProximityNearExecutor(Options()),
            ProximityNearExecutor.HandledProcessId,
            ("input", input),
            ("near", near));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        Dist(ReadFeatures(uri!).Should().ContainSingle().Subject).Should().BeApproximately(500, 1e-6);
    }

    [UnitTest]
    public async Task NearTable_EmitsOneRowPerInputWithNeighbour()
    {
        var input = Uri(Feature(Point(0, 0)), Feature(Point(10, 0)));
        var near = Uri(Feature(Point(1, 0)));

        var (status, uri) = await RunAsync(
            new ProximityNearTableExecutor(Options()),
            ProximityNearTableExecutor.HandledProcessId,
            ("input", input),
            ("near", near));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var rows = ReadFeatures(uri!);
        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(r => r.Geometry == null, "table rows are null-geometry features");
        var first = rows.Single(r => Fid(r, "IN_FID") == 0);
        Dist(first).Should().BeApproximately(GroundMeters((0, 0), (1, 0)), 1);
        var second = rows.Single(r => Fid(r, "IN_FID") == 1);
        Dist(second).Should().BeApproximately(GroundMeters((10, 0), (1, 0)), 1);
    }

    [UnitTest]
    public async Task NearTable_EmptyNearLayer_ProducesNoRows()
    {
        var input = Uri(Feature(Point(0, 0)));

        var (status, uri) = await RunAsync(
            new ProximityNearTableExecutor(Options()),
            ProximityNearTableExecutor.HandledProcessId,
            ("input", input),
            ("near", Uri()));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().BeEmpty();
    }

    [UnitTest]
    public async Task Near_AcrossAntimeridian_FindsCloserNeighbourOnOtherSideOf180()
    {
        var input = Uri(Feature(Point(179.9, 0)));
        var near = Uri(Feature(Point(179, 0)), Feature(Point(-179.9, 0)));

        var (status, uri) = await RunAsync(
            new ProximityNearExecutor(Options()),
            ProximityNearExecutor.HandledProcessId,
            ("input", input),
            ("near", near));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var feature = ReadFeatures(uri!).Should().ContainSingle().Subject;
        Fid(feature, "NEAR_FID").Should().Be(1, "(-179.9, 0) is ~22.3 km across 180 degrees, much nearer than (179, 0) at ~100 km");
        Dist(feature).Should().BeApproximately(GroundMeters((179.9, 0), (-179.9, 0)), 10);
    }

    [UnitTest]
    public async Task Near_AcrossAntimeridianWithSearchRadius_FindsNeighbourWithinRadius()
    {
        var input = Uri(Feature(Point(179.9, 0)));
        var near = Uri(Feature(Point(179, 0)), Feature(Point(-179.9, 0)));

        var (status, uri) = await RunAsync(
            new ProximityNearTableExecutor(Options()),
            ProximityNearTableExecutor.HandledProcessId,
            ("input", input),
            ("near", near),
            ("searchRadius", "30000"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var row = ReadFeatures(uri!).Should().ContainSingle().Subject;
        Fid(row, "NEAR_FID").Should().Be(1);
        Dist(row).Should().BeApproximately(GroundMeters((179.9, 0), (-179.9, 0)), 10);
    }

    [UnitTest]
    public async Task Near_RegistryGeographicSrid6318_ClassifiesAsGeographicAndMeasuresInMetres()
    {
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(6318);
        var input = InProjectedCrs(Feature(factory.CreatePoint(new Coordinate(0, 45))));
        var near = InProjectedCrs(
            Feature(factory.CreatePoint(new Coordinate(0.9, 45))),
            Feature(factory.CreatePoint(new Coordinate(0, 45.8))));

        var registry = Substitute.For<ICrsRegistry>();
        registry.ResolveBySridAsync(6318, Arg.Any<CancellationToken>())
            .Returns(new CrsDefinition("http://www.opengis.net/def/crs/EPSG/0/6318", 6318, AxisOrder.NorthEast, true));
        await using var services = new ServiceCollection()
            .AddSingleton<IGeographicSridClassifier>(new RegistryGeographicSridClassifier(registry))
            .BuildServiceProvider();
        var frame = new CrsMeasurementFrame(services.GetRequiredService<IServiceScopeFactory>());

        var (status, uri) = await RunAsync(
            new ProximityNearExecutor(Options(), frame),
            ProximityNearExecutor.HandledProcessId,
            ("input", input),
            ("near", near));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var feature = ReadFeatures(uri!).Should().ContainSingle().Subject;
        Fid(feature, "NEAR_FID").Should().Be(0, "EPSG:6318 resolved via the CRS registry ranks by ground metres");
        Dist(feature).Should().BeApproximately(70_900, 709);
    }

    [UnitTheory]
    [InlineData("MISSING")]
    [InlineData("NULL")]
    [InlineData("TEXT")]
    [InlineData("FLOAT")]
    public async Task Near_InvalidNearIdField_FailsInsteadOfReturningRowOrdinal(string kind)
    {
        var input = Uri(Feature(Point(0, 0)));
        var near = kind switch
        {
            "MISSING" => Uri(Feature(Point(1, 0), ("OTHER", 99L))),
            "NULL" => Uri(new Feature(Point(1, 0), new AttributesTable { { "OID", null } })),
            "TEXT" => Uri(Feature(Point(1, 0), ("OID", "abc"))),
            _ => Uri(Feature(Point(1, 0), ("OID", 3.5))),
        };

        var (status, _) = await RunAsync(
            new ProximityNearExecutor(Options()),
            ProximityNearExecutor.HandledProcessId,
            ("input", input),
            ("near", near),
            ("nearIdField", "OID"));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task NearTable_MissingInputIdField_FailsInsteadOfReturningRowOrdinal()
    {
        var input = Uri(Feature(Point(0, 0), ("OTHER", 1L)));
        var near = Uri(Feature(Point(1, 0)));

        var (status, _) = await RunAsync(
            new ProximityNearTableExecutor(Options()),
            ProximityNearTableExecutor.HandledProcessId,
            ("input", input),
            ("near", near),
            ("inputIdField", "MISSING_ID"));

        status.Should().Be(ExecutionJobStatus.Failed);
    }
}

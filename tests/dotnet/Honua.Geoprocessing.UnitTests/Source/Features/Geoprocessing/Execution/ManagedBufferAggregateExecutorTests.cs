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
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class ManagedBufferAggregateExecutorTests : ManagedExecutorTestBase
{
    private const int WebMercator = 3857;
    private const int CaliforniaZone3Feet = 2227;
    private const double MetersPerDegreeAtEquator = 111319.49;

    private static Point PointIn(int srid, double x, double y)
        => NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(srid).CreatePoint(new Coordinate(x, y));

    private static string InCrs(int srid, params IFeature[] features)
    {
        features.Should().AllSatisfy(feature => feature.Geometry.SRID.Should().Be(srid));
        return FeatureCollectionArtifact.BuildDataUri(FeatureCollectionArtifact.WriteFeatureCollection(features, "source.test"));
    }

    [UnitTest]
    public async Task WithoutSourceCrs_LabelledWgs84Input_BuffersFeetGeodesically()
    {
        var (status, uri) = await RunAsync(
            new ManagedBufferAggregateExecutor(Options()),
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", InCrs(4326, Feature(PointIn(4326, 0, 0)))),
            ("distance", "500"),
            ("unit", "feet"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().ContainSingle().Subject.Geometry.EnvelopeInternal.Width
            .Should().BeApproximately(2 * 152.4 / MetersPerDegreeAtEquator, 1e-5);
    }

    [UnitTest]
    public async Task WithoutSourceCrs_LabelledWebMercatorInput_BuffersFeetOnTheGround()
    {
        var center = GeodesicTestOracle.LonLatToWebMercator(-122, 45);

        var (status, uri) = await RunAsync(
            new ManagedBufferAggregateExecutor(Options()),
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", InCrs(WebMercator, Feature(PointIn(WebMercator, center.X, center.Y)))),
            ("distance", "500"),
            ("unit", "feet"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        FeatureCollectionArtifact.TryParseDataUri(uri, out var labelled, out _).Should().BeTrue();
        var buffered = labelled.Should().ContainSingle().Subject.Geometry;
        buffered.SRID.Should().Be(WebMercator);
        buffered.Coordinates
            .Select(coordinate => GeodesicTestOracle.VincentyMeters((-122, 45), GeodesicTestOracle.WebMercatorToLonLat(coordinate.X, coordinate.Y)))
            .Should().OnlyContain(radius => Math.Abs(radius - 152.4) <= 1.524, "500 ft is 152.4 m on the ground, not 152.4 Mercator units");
    }

    [UnitTest]
    public async Task WithoutSourceCrs_LabelledStatePlaneFeetInput_BuffersInFeet()
    {
        var (status, uri) = await RunAsync(
            new ManagedBufferAggregateExecutor(Options()),
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", InCrs(CaliforniaZone3Feet, Feature(PointIn(CaliforniaZone3Feet, 6_000_000, 2_000_000)))),
            ("distance", "500"),
            ("unit", "feet"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().ContainSingle().Subject.Geometry.EnvelopeInternal.Width
            .Should().BeApproximately(2 * 500 * 0.3048 * 3937d / 1200d, 1e-6);
    }

    [UnitTheory]
    [InlineData(3424)]
    [InlineData(3734)]
    [InlineData(3759)]
    [InlineData(2287)]
    public async Task UsSurveyFootStatePlaneInput_BuffersFeetInCrsFeet(int footSrid)
    {
        var (status, uri) = await RunAsync(
            new ManagedBufferAggregateExecutor(Options()),
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", InCrs(footSrid, Feature(PointIn(footSrid, 500_000, 500_000)))),
            ("distance", "500"),
            ("unit", "feet"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        (ReadFeatures(uri!).Should().ContainSingle().Subject.Geometry.EnvelopeInternal.Width / 2)
            .Should().BeApproximately(500, 1, "500 international feet is 499.999 US survey feet");
    }

    [UnitTest]
    public async Task FootCrsResolvedFromRegistry_BuffersInCrsFeet()
    {
        const int OhioNorthHarnFeet = 3753;
        var classifier = Substitute.For<IGeographicSridClassifier>();
        classifier.IsGeographicAsync(OhioNorthHarnFeet, Arg.Any<CancellationToken>()).Returns(false);
        classifier.TryResolveLinearUnitFactorAsync(OhioNorthHarnFeet, Arg.Any<CancellationToken>())
            .Returns(CrsLinearUnitFactor.UsSurveyFootMeters);
        await using var services = new ServiceCollection().AddSingleton(classifier).BuildServiceProvider();
        var frame = new CrsMeasurementFrame(services.GetRequiredService<IServiceScopeFactory>());

        var (status, uri) = await RunAsync(
            new ManagedBufferAggregateExecutor(Options(), frame),
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", InCrs(OhioNorthHarnFeet, Feature(PointIn(OhioNorthHarnFeet, 2_000_000, 500_000)))),
            ("distance", "500"),
            ("unit", "feet"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        (ReadFeatures(uri!).Should().ContainSingle().Subject.Geometry.EnvelopeInternal.Width / 2)
            .Should().BeApproximately(500, 1);
    }

    [UnitTest]
    public async Task WithoutSourceCrs_UnlabelledInputInFeet_IsRefused()
    {
        var (status, _) = await RunAsync(
            new ManagedBufferAggregateExecutor(Options()),
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", InCrs(0, Feature(PointIn(0, 6_000_000, 2_000_000)))),
            ("distance", "500"),
            ("unit", "feet"));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task WithoutSourceCrs_InlineMixedMetreInput_IsRefusedLikeASpilledStream()
    {
        const int UtmZone18North = 32618;
        var mixed = FeatureCollectionArtifact.BuildDataUri(FeatureCollectionArtifact.WriteFeatureCollection(
            [Feature(PointIn(WebMercator, -8_237_000, 4_970_000)), Feature(PointIn(UtmZone18North, 585_000, 4_511_000))],
            "source.test"));

        var (status, _) = await RunAsync(
            new ManagedBufferAggregateExecutor(Options()),
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", mixed),
            ("distance", "10"));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task Dissolve_GroupsBuffersByField_AndCarriesCount()
    {
        var executor = new ManagedBufferAggregateExecutor(Options());

        // Two features in group "A" (overlap after buffering) and one in group "B".
        var input = InCrs(
            WebMercator,
            Feature(PointIn(WebMercator, 0, 0), ("kind", "A")),
            Feature(PointIn(WebMercator, 0.5, 0), ("kind", "A")),
            Feature(PointIn(WebMercator, 100, 100), ("kind", "B")));

        var (status, uri) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", input),
            ("distance", "1"),
            ("unit", "meters"),
            ("dissolve", "true"),
            ("groupByFields", "kind"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2, "one feature per distinct 'kind' group");

        var groupA = features.Single(f => Equals(f.Attributes.GetOptionalValue("kind"), "A"));
        Convert.ToInt64(groupA.Attributes.GetOptionalValue(ManagedBufferAggregateExecutor.CountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(2);

        var groupB = features.Single(f => Equals(f.Attributes.GetOptionalValue("kind"), "B"));
        Convert.ToInt64(groupB.Attributes.GetOptionalValue(ManagedBufferAggregateExecutor.CountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(1);

        // Both group buffers should be valid polygons after the union.
        groupA.Geometry.Should().BeAssignableTo<Polygon>();
        groupB.Geometry.Should().BeAssignableTo<Polygon>();
    }

    [UnitTest]
    public async Task Dissolve_WithoutGroupFields_CollapsesAllInputsIntoOneFeature()
    {
        var executor = new ManagedBufferAggregateExecutor(Options());

        var input = InCrs(
            WebMercator,
            Feature(PointIn(WebMercator, 0, 0)),
            Feature(PointIn(WebMercator, 10, 10)),
            Feature(PointIn(WebMercator, 20, 20)));

        var (status, uri) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", input),
            ("distance", "0.5"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(1, "without groupByFields all inputs dissolve into one feature");
        Convert.ToInt64(features[0].Attributes.GetOptionalValue(ManagedBufferAggregateExecutor.CountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(3);
    }

    [UnitTest]
    public async Task DissolveFalse_EmitsOneBufferedFeaturePerInput()
    {
        var executor = new ManagedBufferAggregateExecutor(Options());

        var input = InCrs(
            WebMercator,
            Feature(PointIn(WebMercator, 0, 0), ("kind", "A")),
            Feature(PointIn(WebMercator, 100, 100), ("kind", "B")));

        var (status, uri) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", input),
            ("distance", "1"),
            ("dissolve", "false"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2, "per-feature buffers when dissolve=false");
        features.Should().AllSatisfy(f =>
            Convert.ToInt64(f.Attributes.GetOptionalValue(ManagedBufferAggregateExecutor.CountAttribute), CultureInfo.InvariantCulture)
                .Should().Be(1));
    }

    [UnitTest]
    public async Task Unit_KilometersIsScaledToCrsUnits()
    {
        var executor = new ManagedBufferAggregateExecutor(Options());

        var input = InCrs(WebMercator, Feature(PointIn(WebMercator, 0, 0)));

        var (status, uri) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", input),
            ("distance", "1"),
            ("unit", "kilometers"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(1);
        var polygon = (Polygon)features[0].Geometry;
        // 1 km buffer ≈ 1000 CRS-unit envelope half-extent.
        polygon.EnvelopeInternal.Width.Should().BeApproximately(2000, 10);
    }

    [UnitTest]
    public async Task MissingDistance_FailsCleanly()
    {
        var executor = new ManagedBufferAggregateExecutor(Options());
        var (status, _) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(0, 0)))));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task UnsupportedUnit_FailsCleanly()
    {
        var executor = new ManagedBufferAggregateExecutor(Options());
        var (status, _) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(0, 0)))),
            ("distance", "1"),
            ("unit", "leagues"));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task MetersOnGeographicSourceCrs_BuffersGeodesicallyInMeters()
    {
        // When the caller declares the input CRS as geographic (EPSG:4326), the executor
        // buffers in meters on a local WGS-84 tangent frame and returns degree coordinates.
        var executor = new ManagedBufferAggregateExecutor(Options());
        var (status, uri) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(0, 0)))),
            ("distance", "1000"),
            ("unit", "meters"),
            ("sourceCrs", "4326"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().ContainSingle();
        features[0].Geometry.EnvelopeInternal.Width.Should().BeApproximately(2.0 * (1000.0 / 111319.49), 1e-3);
    }

    [UnitTest]
    public async Task LinearBufferOnProjectedSourceCrs_IsAccepted()
    {
        // The same declared-CRS guard must NOT block a projected (metric) CRS such as Web
        // Mercator, where a meters buffer is well-defined.
        var executor = new ManagedBufferAggregateExecutor(Options());
        var (status, uri) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(0, 0)))),
            ("distance", "1000"),
            ("unit", "meters"),
            ("sourceCrs", "EPSG:3857"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().HaveCount(1);
    }

    [UnitTest]
    public async Task MetersOnStatePlaneFeetSourceCrs_BuffersInSurveyFeet()
    {
        var executor = new ManagedBufferAggregateExecutor(Options());
        var (status, uri) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(6_000_000, 2_000_000)))),
            ("distance", "100"),
            ("unit", "meters"),
            ("sourceCrs", "EPSG:2227"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().ContainSingle().Subject.Geometry.EnvelopeInternal.Width
            .Should().BeApproximately(2 * 100 * 3937d / 1200d, 1e-6);
        FeatureCollectionArtifact.TryParseDataUri(uri, out var labelled, out _).Should().BeTrue();
        labelled.Single().Geometry.SRID.Should().Be(CaliforniaZone3Feet, "the declared sourceCrs labels the output");
    }

    [UnitTest]
    public async Task GeodesicOnProjectedSourceCrs_IsRejected()
    {
        var executor = new ManagedBufferAggregateExecutor(Options());
        var (status, _) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(6_000_000, 2_000_000)))),
            ("distance", "100"),
            ("geodesic", "true"),
            ("sourceCrs", "EPSG:2227"));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task Dissolve_GroupByFieldsContainingCount_DoesNotThrowAndPreservesCount()
    {
        var executor = new ManagedBufferAggregateExecutor(Options());
        var input = InCrs(
            WebMercator,
            Feature(PointIn(WebMercator, 0, 0), ("COUNT", 10)),
            Feature(PointIn(WebMercator, 0.5, 0), ("COUNT", 10)),
            Feature(PointIn(WebMercator, 100, 100), ("COUNT", 20)));

        var (status, uri) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", input),
            ("distance", "1"),
            ("unit", "meters"),
            ("dissolve", "true"),
            ("groupByFields", "COUNT"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2);
        features.Select(f => Convert.ToInt64(f.Attributes.GetOptionalValue(ManagedBufferAggregateExecutor.CountAttribute), CultureInfo.InvariantCulture))
            .Should().BeEquivalentTo(new[] { 2L, 1L });
    }

    [UnitTest]
    public async Task Dissolve_DuplicateGroupByFields_DoesNotThrow()
    {
        var executor = new ManagedBufferAggregateExecutor(Options());
        var input = InCrs(
            WebMercator,
            Feature(PointIn(WebMercator, 0, 0), ("kind", "A")),
            Feature(PointIn(WebMercator, 0.5, 0), ("kind", "A")));

        var (status, uri) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", input),
            ("distance", "1"),
            ("unit", "meters"),
            ("dissolve", "true"),
            ("groupByFields", "kind,kind"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var feature = ReadFeatures(uri!).Should().ContainSingle().Subject;
        feature.Attributes.GetOptionalValue("kind").Should().Be("A");
        Convert.ToInt64(feature.Attributes.GetOptionalValue(ManagedBufferAggregateExecutor.CountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(2L);
    }

    [UnitTest]
    public async Task Dissolve_GroupByFieldsWithSeparatorAndNullSentinel_KeepsDistinctGroupsSeparate()
    {
        var executor = new ManagedBufferAggregateExecutor(Options());
        var input = InCrs(
            WebMercator,
            Feature(PointIn(WebMercator, 0, 0), ("a", "x\u001fy"), ("b", "z")),
            Feature(PointIn(WebMercator, 50, 50), ("a", "x"), ("b", "y\u001fz")),
            Feature(PointIn(WebMercator, 100, 100), ("a", "\u0000"), ("b", "n")),
            Feature(PointIn(WebMercator, 150, 150), ("a", null!), ("b", "n")));

        var (status, uri) = await RunAsync(
            executor,
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", input),
            ("distance", "1"),
            ("unit", "meters"),
            ("dissolve", "true"),
            ("groupByFields", "a,b"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().HaveCount(4, "neither the field separator nor a literal null sentinel may collapse distinct groups");
    }

    [UnitTheory]
    [InlineData("EPSG:4326")]
    [InlineData("EPSG: 4326")]
    [InlineData("EPSG:04326")]
    [InlineData("epsg: 04326 ")]
    public async Task SourceCrs_NormalizedEpsgSpellings_AreAccepted(string sourceCrs)
    {
        var (status, uri) = await RunAsync(
            new ManagedBufferAggregateExecutor(Options()),
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", InCrs(0, Feature(PointIn(0, 0, 0)))),
            ("sourceCrs", sourceCrs),
            ("distance", "500"),
            ("unit", "feet"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var buffered = ReadFeatures(uri!).Should().ContainSingle().Subject.Geometry;
        buffered.SRID.Should().Be(4326);
        buffered.EnvelopeInternal.Width.Should().BeApproximately(2 * 152.4 / MetersPerDegreeAtEquator, 1e-5);
    }

    [UnitTheory]
    [InlineData("EPSG:0")]
    [InlineData("EPSG:-4326")]
    [InlineData("EPSG:+4326")]
    public async Task SourceCrs_InvalidEpsgSpellings_AreRejected(string sourceCrs)
    {
        var (status, _) = await RunAsync(
            new ManagedBufferAggregateExecutor(Options()),
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", InCrs(0, Feature(PointIn(0, 0, 0)))),
            ("sourceCrs", sourceCrs),
            ("distance", "100"),
            ("unit", "meters"));

        status.Should().Be(ExecutionJobStatus.Failed);
    }
}

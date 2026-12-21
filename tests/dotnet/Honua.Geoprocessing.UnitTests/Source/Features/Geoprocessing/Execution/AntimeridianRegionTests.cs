// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class AntimeridianRegionTests : ManagedExecutorTestBase
{
    private const string FijiBbox = "170,-25,-170,-10";

    [UnitTest]
    public async Task SpatialFilter_BboxCrossingTheAntimeridian_KeepsBothSidesAndDropsTheRest()
    {
        var input = BuildUri(
            Feature(Point(178, -17), ("id", "west")),
            Feature(Point(-175, -20), ("id", "east")),
            Feature(Point(30, -20), ("id", "africa")));

        var (status, uri) = await RunAsync(
            new SpatialFilterTransformExecutor(Options()),
            SpatialFilterTransformExecutor.HandledProcessId,
            ("input", input), ("bbox", FijiBbox));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Select(feature => feature.Attributes.GetOptionalValue("id"))
            .Should().BeEquivalentTo(new object[] { "west", "east" });
    }

    [UnitTest]
    public async Task Clip_BboxCrossingTheAntimeridian_CutsToTheNearSide()
    {
        var box = Point(0, 0).Factory.ToGeometry(new Envelope(160, 175, -20, -15));

        var (status, uri) = await RunAsync(
            new ClipTransformExecutor(Options()),
            ClipTransformExecutor.HandledProcessId,
            ("input", BuildUri(Feature(box))), ("bbox", FijiBbox));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().ContainSingle()
            .Which.Geometry.EnvelopeInternal.Should().Be(new Envelope(170, 175, -20, -15));
    }

    [UnitTest]
    public async Task SpatialFilter_BboxTouchingTheAntimeridian_SelectsTheOtherSide()
    {
        var (status, uri) = await RunAsync(
            new SpatialFilterTransformExecutor(Options()),
            SpatialFilterTransformExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(-175, -20)))), ("bbox", "180,-25,-170,-10"), ("predicate", "within"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().ContainSingle();
    }

    [Theory]
    [InlineData("180,-25,-170,-10", 180)]
    [InlineData("180,-25,-170,-10", -180)]
    [InlineData("170,-25,-180,-10", -180)]
    [InlineData("170,-25,-180,-10", 180)]
    [Trait("Tier", "Fast")]
    public async Task SpatialFilter_BboxEndingOnTheAntimeridian_KeepsAFeatureOnTheMeridian(string bbox, double longitude)
    {
        var (status, uri) = await RunAsync(
            new SpatialFilterTransformExecutor(Options()),
            SpatialFilterTransformExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(longitude, -20)))), ("bbox", bbox));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().ContainSingle();
    }

    [Theory]
    [InlineData("500000,0,400000,10")]
    [InlineData("0,10,10,0")]
    [Trait("Tier", "Fast")]
    public async Task SpatialFilter_InvertedBbox_IsRejected(string bbox)
    {
        var (status, _) = await RunAsync(
            new SpatialFilterTransformExecutor(Options()),
            SpatialFilterTransformExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(5, 5)))), ("bbox", bbox));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task SpatialFilter_AntimeridianBboxOnProjectedFeatures_IsRejected()
    {
        var projected = DataUriPrefix + Convert.ToBase64String("""
            {"type":"FeatureCollection","srid":3857,"features":[
            {"type":"Feature","geometry":{"type":"Point","coordinates":[5,5]},"properties":{}}]}
            """u8);

        var (status, _) = await RunAsync(
            new SpatialFilterTransformExecutor(Options()),
            SpatialFilterTransformExecutor.HandledProcessId,
            ("input", projected), ("bbox", "10,0,-10,10"));

        status.Should().Be(ExecutionJobStatus.Failed);
    }
}

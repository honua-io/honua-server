// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using static Honua.Server.Tests.Features.Geoprocessing.Execution.ManagedExecutorTestHarness;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

// The input streams in Web Mercator (a layer read without outSrid); the second layer is inline
// GeoJSON in WGS 84. Both describe the same ground, so the overlay must compare them in one CRS.
public sealed class OverlayExecutorSridTests
{
    private const double EarthRadiusMeters = 6378137.0;

    [UnitTest]
    public async Task Intersect_SecondLayerInAnotherSrid_IsComparedInTheInputSrid()
    {
        var (status, uri) = await RunAsync(
            new OverlayIntersectExecutor(Options()),
            OverlayIntersectExecutor.HandledProcessId,
            ("input", await MercatorTileAsync()),
            ("overlay", Uri(Feature(Box(5, 0, 15, 10)))));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var envelope = ReadFeatures(uri!).Should().ContainSingle().Which.Geometry.EnvelopeInternal;
        envelope.MinX.Should().BeApproximately(MercatorX(5), 0.01, "the overlay starts at 5 degrees east");
        envelope.MaxX.Should().BeApproximately(MercatorX(10), 0.01);
    }

    [UnitTest]
    public async Task Erase_SecondLayerInAnotherSrid_IsComparedInTheInputSrid()
    {
        var (status, uri) = await RunAsync(
            new OverlayEraseExecutor(Options()),
            OverlayEraseExecutor.HandledProcessId,
            ("input", await MercatorTileAsync()),
            ("erase", Uri(Feature(Box(5, 0, 15, 10)))));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var envelope = ReadFeatures(uri!).Should().ContainSingle().Which.Geometry.EnvelopeInternal;
        envelope.MinX.Should().BeApproximately(0, 0.01);
        envelope.MaxX.Should().BeApproximately(MercatorX(5), 0.01, "everything east of 5 degrees is erased");
    }

    private static double MercatorX(double longitude) => EarthRadiusMeters * longitude * Math.PI / 180.0;

    private static double MercatorY(double latitude)
        => EarthRadiusMeters * Math.Log(Math.Tan(Math.PI / 4.0 + latitude * Math.PI / 360.0));

    private static async Task<string> MercatorTileAsync()
    {
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(3857);
        var tile = factory.CreatePolygon(
        [
            new Coordinate(MercatorX(0), MercatorY(0)),
            new Coordinate(MercatorX(10), MercatorY(0)),
            new Coordinate(MercatorX(10), MercatorY(10)),
            new Coordinate(MercatorX(0), MercatorY(10)),
            new Coordinate(MercatorX(0), MercatorY(0)),
        ]);
        var spillPath = FeatureStreamArtifact.AllocateSpillPath(
            Options().CurrentValue.OutputRootDirectory, "srid-op", "overlay");
        return await FeatureStreamArtifact.WriteStreamAsync(spillPath, Single(Feature(tile, ("name", "tile"))), CancellationToken.None);
    }

    private static async IAsyncEnumerable<IFeature> Single(IFeature feature)
    {
        await Task.CompletedTask;
        yield return feature;
    }
}

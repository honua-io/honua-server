// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using NetTopologySuite.Features;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Features.Import;

public sealed class GpxElevationRoundtripTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("trk", "trkseg", "trkpt")]
    [InlineData("rte", "", "rtept")]
    public async Task ImportExport_TrackAndRouteElevations_PreserveEverySample(string container, string segment, string point)
    {
        var openSegment = segment.Length > 0 ? $"<{segment}>" : "";
        var closeSegment = segment.Length > 0 ? $"</{segment}>" : "";
        var xml = $"<gpx><{container}><name>Profile</name>{openSegment}" +
            $"<{point} lat=\"21.1234567890123\" lon=\"-157.1234567890123\"><ele>30.1234567890123</ele></{point}>" +
            $"<{point} lat=\"22\" lon=\"-156\"><ele>-40.25</ele></{point}>" +
            $"<{point} lat=\"23\" lon=\"-155\"><ele>0</ele></{point}>" +
            $"{closeSegment}</{container}></gpx>";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var imported = new List<IFeature>();
        await foreach (var feature in GpxFormatReader.ReadStreamingAsync(input, CancellationToken.None))
        {
            imported.Add(feature);
        }

        var source = Assert.Single(imported);
        // GeoJSON is a supported output for GPX-imported features and retains elevation.
        using var exported = new MemoryStream(Encoding.UTF8.GetBytes(new GeoJsonWriter { Dimension = 3 }.Write(new FeatureCollection { source })));
        var reimported = new List<IFeature>();
        await foreach (var feature in new StreamingGeoJsonReader().ReadFeaturesAsync(exported))
        {
            reimported.Add(feature);
        }

        var roundtrip = Assert.Single(reimported);
        Assert.Equal("LineString", roundtrip.Geometry.GeometryType);
        Assert.Equal(3, roundtrip.Geometry.NumPoints);
        Assert.Equal(new[] { -157.1234567890123, -156, -155 }, roundtrip.Geometry.Coordinates.Select(c => c.X));
        Assert.Equal(new[] { 21.1234567890123, 22, 23 }, roundtrip.Geometry.Coordinates.Select(c => c.Y));
        Assert.Equal(new[] { 30.1234567890123, -40.25, 0 }, roundtrip.Geometry.Coordinates.Select(c => c.Z));
        Assert.All(roundtrip.Geometry.Coordinates, c => Assert.True(double.IsNaN(c.M)));
        Assert.Equal("Profile", Assert.IsType<string>(roundtrip.Attributes["name"]));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ImportExport_DisconnectedElevatedSegments_PreserveTopologyAndSamples()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("""
            <gpx><trk><name>Profile</name>
            <trkseg><trkpt lat="0" lon="0"><ele>30</ele></trkpt><trkpt lat="0" lon="1"><ele>40</ele></trkpt></trkseg>
            <trkseg><trkpt lat="0" lon="10"><ele>50</ele></trkpt><trkpt lat="0" lon="11"><ele>60</ele></trkpt></trkseg>
            <trkseg><trkpt lat="0" lon="20"><ele>70</ele></trkpt></trkseg>
            </trk></gpx>
            """));
        var source = new FeatureCollection();
        await foreach (var feature in GpxFormatReader.ReadStreamingAsync(input, CancellationToken.None))
        {
            source.Add(feature);
        }

        using var exported = new MemoryStream(Encoding.UTF8.GetBytes(new GeoJsonWriter { Dimension = 3 }.Write(source)));
        var reimported = new List<IFeature>();
        await foreach (var feature in new StreamingGeoJsonReader().ReadFeaturesAsync(exported))
        {
            reimported.Add(feature);
        }

        var roundtrip = Assert.Single(reimported);
        Assert.Equal("GeometryCollection", roundtrip.Geometry.GeometryType);
        Assert.Equal(3, roundtrip.Geometry.NumGeometries);
        Assert.Equal(2, roundtrip.Geometry.Length);
        Assert.Equal(new[] { 0d, 1d, 10d, 11d, 20d }, roundtrip.Geometry.Coordinates.Select(c => c.X));
        Assert.All(roundtrip.Geometry.Coordinates, c => Assert.Equal(0, c.Y));
        Assert.Equal(new[] { 30d, 40d, 50d, 60d, 70d }, roundtrip.Geometry.Coordinates.Select(c => c.Z));
        Assert.All(roundtrip.Geometry.Coordinates, c => Assert.True(double.IsNaN(c.M)));
        Assert.Equal("Profile", Assert.IsType<string>(roundtrip.Attributes["name"]));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_MissingElevation_DoesNotInventOrShiftSamples()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("""
            <gpx><trk><trkseg>
            <trkpt lat="0" lon="0"><ele>30</ele></trkpt>
            <trkpt lat="1" lon="1"><extensions><ext:ele xmlns:ext="urn:example:extension">999</ext:ele></extensions></trkpt>
            <trkpt lat="2" lon="2"><ele>40</ele></trkpt>
            </trkseg></trk></gpx>
            """));
        var features = new List<IFeature>();
        await foreach (var feature in GpxFormatReader.ReadStreamingAsync(input, CancellationToken.None))
        {
            features.Add(feature);
        }

        var geometry = Assert.Single(features).Geometry;
        Assert.Equal(3, geometry.NumPoints);
        Assert.Equal(30, geometry.Coordinates[0].Z);
        Assert.True(double.IsNaN(geometry.Coordinates[1].Z));
        Assert.Equal(40, geometry.Coordinates[2].Z);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("")]
    [InlineData("not-a-number")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public async Task ReadStreamingAsync_InvalidElevation_ReportsTheRouteAsUnreadableInsteadOfDiscardingValue(string elevation)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(
            $"<gpx><rte><rtept lat=\"0\" lon=\"0\"><ele>{elevation}</ele></rtept><rtept lat=\"1\" lon=\"1\"/></rte></gpx>"));
        await using var features = GpxFormatReader.ReadStreamingAsync(input, CancellationToken.None).GetAsyncEnumerator();

        Assert.True(await features.MoveNextAsync());
        var unreadable = Assert.IsType<UnreadableSourceFeature>(features.Current);
        Assert.Contains("elevation", unreadable.Reason, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_WaypointElevation_PreservesCoordinateZAndIgnoresExtensionElevation()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("""
            <gpx>
              <wpt lat="21.5" lon="-157.5"><ele>123.45</ele><name>Summit</name></wpt>
              <wpt lat="22.0" lon="-158.0"><extensions><ext:ele xmlns:ext="urn:example:ext">999</ext:ele></extensions></wpt>
            </gpx>
            """));
        var features = new List<IFeature>();
        await foreach (var feature in GpxFormatReader.ReadStreamingAsync(input, CancellationToken.None))
        {
            features.Add(feature);
        }

        Assert.Equal(2, features.Count);
        Assert.Equal(123.45, features[0].Geometry.Coordinate.Z);
        Assert.Equal("Summit", features[0].Attributes["name"]);
        Assert.True(double.IsNaN(features[1].Geometry.Coordinate.Z));
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("")]
    [InlineData("not-a-number")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public async Task ReadStreamingAsync_WaypointWithInvalidElevation_ReportsUnreadable(string elevation)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(
            $"<gpx><wpt lat=\"0\" lon=\"0\"><ele>{elevation}</ele></wpt></gpx>"));
        await using var features = GpxFormatReader.ReadStreamingAsync(input, CancellationToken.None).GetAsyncEnumerator();

        Assert.True(await features.MoveNextAsync());
        var unreadable = Assert.IsType<UnreadableSourceFeature>(features.Current);
        Assert.Contains("elevation", unreadable.Reason, StringComparison.Ordinal);
    }

}

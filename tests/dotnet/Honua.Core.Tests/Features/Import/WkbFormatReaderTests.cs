// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Features.Import;

// A WKB payload (one or more concatenated WKB geometries) must import instead of failing with a
// generic "Multipart import request is invalid."
public sealed class WkbFormatReaderTests
{
    private static async Task<List<NetTopologySuite.Features.IFeature>> ReadAsync(byte[] bytes, ImportLimits? limits = null)
    {
        await using var stream = new MemoryStream(bytes);
        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in WkbFormatReader.ReadStreamingAsync(stream, limits, CancellationToken.None))
        {
            features.Add(feature);
        }

        return features;
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_ConcatenatedWkbPoints_ReturnsGeometryFeatures()
    {
        var factory = new GeometryFactory();
        var writer = new WKBWriter();
        using var buffer = new MemoryStream();
        buffer.Write(writer.Write(factory.CreatePoint(new Coordinate(-156.30, 20.80))));
        buffer.Write(writer.Write(factory.CreatePoint(new Coordinate(-156.40, 20.90))));

        var features = await ReadAsync(buffer.ToArray());

        features.Should().HaveCount(2);
        features[0].Geometry.Should().BeOfType<Point>();
        features[0].Geometry!.Coordinate.X.Should().Be(-156.30);
        features[1].Geometry!.Coordinate.Y.Should().Be(20.90);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_SingleWkbPolygon_ReturnsPolygon()
    {
        var factory = new GeometryFactory();
        var polygon = factory.CreatePolygon(new[]
        {
            new Coordinate(0, 0),
            new Coordinate(0, 10),
            new Coordinate(10, 10),
            new Coordinate(10, 0),
            new Coordinate(0, 0)
        });
        var bytes = new WKBWriter().Write(polygon);

        var features = await ReadAsync(bytes);

        features.Should().ContainSingle();
        features[0].Geometry.Should().BeAssignableTo<Polygon>();
        features[0].Geometry!.Area.Should().BeApproximately(100, 0.001);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PayloadExceedingMaxMemoryBytes_ThrowsInvalidDataException()
    {
        var bytes = new WKBWriter().Write(new GeometryFactory().CreatePoint(new Coordinate(1, 2)));
        var limits = new ImportLimits { MaxMemoryBytes = bytes.Length - 1 };

        var act = async () =>
        {
            await using var stream = new MemoryStream(bytes);
            await foreach (var feature in WkbFormatReader.ReadStreamingAsync(stream, limits, CancellationToken.None))
            {
                _ = feature;
            }
        };

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*maximum buffered size*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public Task ReadStreamingAsync_OneGeometryExceedsTheVertexLimit_RejectsOnlyThatGeometry()
        => AssertOnlyOversizedGeometryRejectedAsync("LINESTRING (0 0, 1 0, 2 0, 3 0)", CreateLimits() with { MaxVertices = 3 }, "vertex count");

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("POLYGON ((0 0, 9 0, 9 9, 0 0), (2 1, 3 1, 3 2, 2 1))")]
    [InlineData("MULTIPOLYGON (((0 0, 9 0, 9 9, 0 0)), ((20 0, 29 0, 29 9, 20 0)))")]
    public Task ReadStreamingAsync_OneGeometryExceedsTheRingLimit_RejectsOnlyThatGeometry(string oversizedWkt)
        => AssertOnlyOversizedGeometryRejectedAsync(oversizedWkt, CreateLimits() with { MaxRings = 1 }, "ring count");

    [Trait("Tier", "Fast")]
    [Fact]
    public Task ReadStreamingAsync_OneGeometryExceedsTheSizeLimit_RejectsOnlyThatGeometry()
        => AssertOnlyOversizedGeometryRejectedAsync("LINESTRING (0 0, 1 0, 2 0, 3 0)", CreateLimits() with { MaxWkbSize = 40 }, "geometry size");

    private static ImportLimits CreateLimits()
        => new() { MaxMemoryBytes = 4096, MaxWkbSize = 4096, MaxVertices = 100, MaxRings = 10 };

    private static async Task AssertOnlyOversizedGeometryRejectedAsync(string oversizedWkt, ImportLimits limits, string expectedReason)
    {
        var writer = new WKBWriter();
        var point = writer.Write(new GeometryFactory().CreatePoint(new Coordinate(1, 2)));
        byte[] bytes = [.. point, .. writer.Write(new WKTReader().Read(oversizedWkt)), .. point];

        var features = await ReadAsync(bytes, limits);

        features.Should().HaveCount(3);
        features[0].Geometry.Should().BeAssignableTo<Point>();
        var rejected = features[1].Should().BeOfType<UnreadableSourceFeature>().Subject;
        rejected.FeatureIndex.Should().Be(1);
        rejected.Reason.Should().Contain(expectedReason);
        features[2].Geometry.Should().BeAssignableTo<Point>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_GeometryOverALimitIsAlsoTruncated_ThrowsInvalidDataException()
    {
        var bytes = new WKBWriter().Write(new WKTReader().Read("MULTIPOINT ((0 0), (1 0), (2 0))"))[..^4];
        var act = () => ReadAsync(bytes, new ImportLimits { MaxVertices = 1 });

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*truncated*");
    }
}

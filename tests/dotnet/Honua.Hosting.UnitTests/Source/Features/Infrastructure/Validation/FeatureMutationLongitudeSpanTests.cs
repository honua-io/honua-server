// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Validation;

public sealed class FeatureMutationLongitudeSpanTests
{
    private const int LongestProtocolMessage = 200;

    private readonly IGeometryValidator _geometryValidator = Substitute.For<IGeometryValidator>();

    public FeatureMutationLongitudeSpanTests()
    {
        _geometryValidator.ValidateWkb(Arg.Any<byte[]?>()).Returns(GeometryValidationResult.Success());
        _geometryValidator.ValidateCompleteAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GeometryValidationResult.Success()));
    }

    [UnitTheory]
    [InlineData("LINESTRING (-120 20, 120 25)", "Edge (-120, 20) to (120, 25) spans 240 degrees of longitude")]
    [InlineData("LINESTRING (150 0, 170 0, -170 5)", "Edge (170, 0) to (-170, 5) spans 340 degrees of longitude")]
    [InlineData("LINESTRING (0 0, 180 0, -180 5)", "Edge (180, 0) to (-180, 5) spans 360 degrees of longitude")]
    [InlineData("MULTILINESTRING ((0 0, 10 0), (100 0, -100 0))", "Edge (100, 0) to (-100, 0) spans 200 degrees of longitude")]
    [InlineData("POLYGON ((170 0, -170 0, -170 10, 170 10, 170 0))", "Edge (170, 0) to (-170, 0) spans 340 degrees of longitude")]
    [InlineData(
        "POLYGON ((-180 -80, 0 -80, 180 -80, 180 80, 0 80, -180 80, -180 -80), (-100 0, 100 0, 0 10, -100 0))",
        "Edge (-100, 0) to (100, 0) spans 200 degrees of longitude")]
    [InlineData("MULTIPOLYGON (((10 0, 20 0, 20 10, 10 0)), ((-95 0, 95 0, 95 10, -95 0)))", "Edge (-95, 0) to (95, 0) spans 190 degrees of longitude")]
    public async Task ValidateGeometryAsync_EdgeOverHalfTheWorld_IsRefusedNamingTheEdge(string wkt, string expectedEdge)
    {
        var geographic = await ValidateAsync(Read(wkt), MetadataV2SpatialReference.Wgs84);
        var webMercator = await ValidateAsync(ToWebMercator(wkt), MetadataV2SpatialReference.WebMercator);

        foreach (var result in new[] { geographic, webMercator })
        {
            result.IsValid.Should().BeFalse();
            result.Geometry.Should().BeNull();
            result.ErrorMessage.Should().StartWith(expectedEdge)
                .And.Contain("Split the shape at the antimeridian or add intermediate points.");
        }
    }

    [UnitTheory]
    [InlineData("POINT (180 0)")]
    [InlineData("MULTIPOINT ((-170 0), (170 0))")]
    [InlineData("LINESTRING (-90 0, 90 0)")]
    [InlineData("LINESTRING (-180 0, 0 0, 180 0)")]
    [InlineData("LINESTRING (-120 20, 0 22, 120 25)")]
    [InlineData("MULTILINESTRING ((170 0, 180 2.5), (-180 2.5, -170 5))")]
    [InlineData("POLYGON ((-180 -80, 0 -80, 180 -80, 180 80, 0 80, -180 80, -180 -80))")]
    public async Task ValidateGeometryAsync_EveryEdgeWithinHalfTheWorld_IsStoredAsSent(string wkt)
    {
        var geographic = Read(wkt);
        var webMercator = ToWebMercator(wkt);

        var geographicResult = await ValidateAsync(geographic, MetadataV2SpatialReference.Wgs84);
        var webMercatorResult = await ValidateAsync(webMercator, MetadataV2SpatialReference.WebMercator);

        geographicResult.IsValid.Should().BeTrue(geographicResult.ErrorMessage);
        geographicResult.Geometry.Should().Equal(Write(geographic));
        webMercatorResult.IsValid.Should().BeTrue(webMercatorResult.ErrorMessage);
        webMercatorResult.Geometry.Should().Equal(Write(webMercator));
    }

    [UnitTest]
    public async Task ValidateGeometryAsync_LongCoordinates_KeepsTheMessageWithinEveryProtocolsLimit()
    {
        var result = await ValidateAsync(
            Read("LINESTRING (-179.12345678901 -89.12345678901, 179.12345678901 -88.12345678901)"), MetadataV2SpatialReference.Wgs84);

        result.ErrorMessage.Should().Contain("(-179.123457, -89.123457) to (179.123457, -88.123457)");
        result.ErrorMessage!.Length.Should().BeLessThan(LongestProtocolMessage);
    }

    [UnitTest]
    public async Task ValidateGeometryAsync_ShapeOverTheSizeLimit_IsRefusedBeforeItsEdgesAreRead()
    {
        _geometryValidator.ValidateWkb(Arg.Any<byte[]?>()).Returns(GeometryValidationResult.Failure(
            ValidationErrorCode.TooManyVertices, "Geometry has too many vertices"));

        var result = await ValidateAsync(Read("LINESTRING (-120 20, 120 25)"), MetadataV2SpatialReference.Wgs84);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Be("Geometry has too many vertices");
    }

    private Task<GeometryMutationResult> ValidateAsync(Geometry geometry, MetadataV2SpatialReference spatialReference)
        => new FeatureMutationValidator(_geometryValidator).ValidateGeometryAsync(
            new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "layer" },
                Spatial = new MetadataV2ObjectSpatial
                {
                    SpatialReference = spatialReference,
                    GeometryType = MetadataV2GeometryType.None,
                },
            },
            Write(geometry),
            CancellationToken.None);

    private static byte[] Write(Geometry geometry) => new WKBWriter().Write(geometry);

    private static Geometry Read(string wkt) => new WKTReader().Read(wkt);

    private static Geometry ToWebMercator(string wkt)
    {
        var geometry = Read(wkt);
        foreach (var coordinate in geometry.Coordinates)
        {
            (coordinate.X, coordinate.Y) = WebMercatorMath.LonLatToWebMercator(coordinate.X, coordinate.Y);
        }

        geometry.GeometryChanged();
        return geometry;
    }
}

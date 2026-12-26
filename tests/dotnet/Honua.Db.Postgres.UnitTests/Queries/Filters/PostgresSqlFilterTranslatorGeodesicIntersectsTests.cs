// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Queries.Filters;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Queries.Filters;

[Trait("Tier", "Fast")]
public sealed class PostgresSqlFilterTranslatorGeodesicIntersectsTests
{
    private readonly PostgresSqlFilterTranslator _translator = new();
    private readonly GeometryFactory _factory = new(new PrecisionModel(), 4326);
    private readonly WKBWriter _wkbWriter = new();

    private static MetadataV2Object CreateGeographicResource(
        MetadataV2GeometryType geometryType = MetadataV2GeometryType.Point)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "res-test-layer",
                Name = "test_layer",
                Description = "Test layer for geodesic SQL translation",
            },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = geometryType,
                PrimaryGeometryField = "geom",
            },
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "objectid",
                    Type = MetadataV2FieldType.Integer,
                    Nullable = false,
                    SemanticRoles = ["id.primary"],
                },
                new MetadataV2Field
                {
                    Name = "geom",
                    Type = MetadataV2FieldType.Geometry,
                    Nullable = false,
                    SemanticRoles = ["geometry.primary"],
                }
            ],
        };

    private byte[] CreateCircleWkb((double Lon, double Lat) center, double radiusDeg, int segments)
    {
        var coords = new Coordinate[segments + 1];
        for (var i = 0; i < segments; i++)
        {
            var angle = 2.0 * Math.PI * i / segments;
            coords[i] = new Coordinate(
                center.Lon + (radiusDeg * Math.Cos(angle)),
                center.Lat + (radiusDeg * Math.Sin(angle)));
        }

        coords[segments] = coords[0].Copy();
        return _wkbWriter.Write(_factory.CreatePolygon(coords));
    }

    private byte[] CreateRectangleWkb((double X, double Y) min, (double X, double Y) max)
        => _wkbWriter.Write(_factory.CreatePolygon(
        [
            new Coordinate(min.X, min.Y),
            new Coordinate(max.X, min.Y),
            new Coordinate(max.X, max.Y),
            new Coordinate(min.X, max.Y),
            new Coordinate(min.X, min.Y)
        ]));

    [Fact]
    public void Translate_GeodesicIntersects_DensePolygon_UsesBufferBracketedInitPlanPrefilter()
    {
        var wkb = CreateCircleWkb((-120, 32), 0.8, 1200);
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            new GeometryLiteral(wkb, 4326, "POLYGON(...)"))
        {
            Geodesic = true
        };

        var result = _translator.Translate(spatial, CreateGeographicResource());

        result.Sql.Should().Contain("\"geom\"::geometry && (SELECT ST_Expand(ST_GeomFromWKB(@p0, @p1), @p2))");
        result.Sql.Should().Contain("ST_Covers((SELECT ST_Buffer(ST_GeomFromWKB(@p0, @p1), -@p2, 'quad_segs=2 join=round')), \"geom\"::geometry)");
        result.Sql.Should().Contain("ST_Intersects((SELECT ST_Buffer(ST_GeomFromWKB(@p0, @p1), @p2, 'quad_segs=2 join=round')), \"geom\"::geometry)");
        result.Sql.Should().Contain("ST_Intersects((\"geom\"::geometry)::geography, (SELECT ST_GeomFromWKB(@p0, @p1)::geography))");
        result.Parameters.Should().HaveCount(3);
        result.Parameters[2].Should().BeOfType<double>()
            .Which.Should().BeGreaterThan(0).And.BeLessThan(0.01);
    }

    [Fact]
    public void Translate_GeodesicIntersects_ReversedPolygonOperands_UsesBufferBracketedPrefilter()
    {
        var wkb = CreateRectangleWkb((-122, 37), (-121, 38));
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new GeometryLiteral(wkb, 4326, "POLYGON(...)"),
            new PropertyReference("geom"))
        {
            Geodesic = true
        };

        var result = _translator.Translate(spatial, CreateGeographicResource());

        result.Sql.Should().Contain("ST_Covers((SELECT ST_Buffer(ST_GeomFromWKB(@p0, @p1), -@p2, 'quad_segs=2 join=round')), \"geom\"::geometry)");
        result.Parameters.Should().HaveCount(3);
    }

    [Fact]
    public void Translate_GeodesicIntersects_MultiPolygon_UsesBufferBracketedPrefilter()
    {
        var p1 = _factory.CreatePolygon(
        [
            new Coordinate(-122, 31),
            new Coordinate(-121, 31),
            new Coordinate(-121, 32),
            new Coordinate(-122, 32),
            new Coordinate(-122, 31)
        ]);
        var p2 = _factory.CreatePolygon(
        [
            new Coordinate(-119, 31),
            new Coordinate(-118, 31),
            new Coordinate(-118, 32),
            new Coordinate(-119, 32),
            new Coordinate(-119, 31)
        ]);
        var wkb = _wkbWriter.Write(_factory.CreateMultiPolygon([p1, p2]));
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            new GeometryLiteral(wkb, 4326, "MULTIPOLYGON(...)"))
        {
            Geodesic = true
        };

        var result = _translator.Translate(spatial, CreateGeographicResource());

        result.Sql.Should().Contain("ST_Covers((SELECT ST_Buffer(");
        result.Parameters.Should().HaveCount(3);
    }

    [Fact]
    public void TryComputeGeodesicBufferMarginDegrees_WideEdge_ExceedsExactGeodesicDeviation()
    {
        // PostGIS ST_HausdorffDistance for (-124 33 -> -116 33) vs ST_Segmentize(::geography, 1000) is ~0.063861 deg.
        var wkb = CreateRectangleWkb((-124, 31), (-116, 33));

        var margin = PostgresSqlFilterTranslator.ComputeGeodesicBufferMarginDegrees(wkb);

        margin.Should().NotBeNull();
        margin!.Value.Should().BeGreaterThan(0.063861);
        margin.Value.Should().BeLessThan(1.0);
    }

    [Fact]
    public void Translate_GeodesicIntersects_AntimeridianPolygon_FallsBackToGeographyCasts()
    {
        var wkb = CreateRectangleWkb((170, -10), (-170, 10));
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            new GeometryLiteral(wkb, 4326, "POLYGON(...)"))
        {
            Geodesic = true
        };

        var result = _translator.Translate(spatial, CreateGeographicResource());

        result.Sql.Should().Be("ST_Intersects(\"geom\"::geometry::geography, ST_GeomFromWKB(@p0, @p1)::geography)");
        result.Parameters.Should().HaveCount(2);
    }

    [Fact]
    public void Translate_GeodesicIntersects_PointLiteral_FallsBackToGeographyCasts()
    {
        var wkb = _wkbWriter.Write(_factory.CreatePoint(new Coordinate(-122.4, 37.8)));
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            new GeometryLiteral(wkb, 4326, "POINT(-122.4 37.8)"))
        {
            Geodesic = true
        };

        var result = _translator.Translate(spatial, CreateGeographicResource());

        result.Sql.Should().Be("ST_Intersects(\"geom\"::geometry::geography, ST_GeomFromWKB(@p0, @p1)::geography)");
        result.Parameters.Should().HaveCount(2);
    }

    [Fact]
    public void Translate_GeodesicIntersects_MultiPointLayer_UsesBufferBracketedPrefilter()
    {
        var wkb = CreateCircleWkb((-120, 32), 0.8, 1200);
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            new GeometryLiteral(wkb, 4326, "POLYGON(...)"))
        {
            Geodesic = true
        };

        var result = _translator.Translate(spatial, CreateGeographicResource(MetadataV2GeometryType.MultiPoint));

        result.Sql.Should().Contain("ST_Covers((SELECT ST_Buffer(");
        result.Parameters.Should().HaveCount(3);
    }

    [Theory]
    [InlineData(MetadataV2GeometryType.LineString)]
    [InlineData(MetadataV2GeometryType.MultiLineString)]
    [InlineData(MetadataV2GeometryType.Polygon)]
    [InlineData(MetadataV2GeometryType.MultiPolygon)]
    [InlineData(MetadataV2GeometryType.None)]
    public void Translate_GeodesicIntersects_NonPointLayer_UsesInitPlanGeographyWithoutPlanarPrefilter(
        MetadataV2GeometryType geometryType)
    {
        // Stored lines/polygons can curve along great circles or cross the antimeridian
        // even when their planar bbox misses the filter polygon's expanded envelope.
        var wkb = CreateCircleWkb((-120, 32), 0.8, 1200);
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            new GeometryLiteral(wkb, 4326, "POLYGON(...)"))
        {
            Geodesic = true
        };

        var result = _translator.Translate(spatial, CreateGeographicResource(geometryType));

        result.Sql.Should().Be("ST_Intersects(\"geom\"::geometry::geography, (SELECT ST_GeomFromWKB(@p0, @p1)::geography))");
        result.Sql.Should().NotContain("&&");
        result.Sql.Should().NotContain("ST_Buffer");
        result.Parameters.Should().HaveCount(2);
    }
}

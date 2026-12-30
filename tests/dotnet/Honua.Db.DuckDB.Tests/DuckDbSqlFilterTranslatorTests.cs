// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.DuckDB.Queries.Filters;

namespace Honua.Db.DuckDB.Tests;

public sealed class DuckDbSqlFilterTranslatorTests
{
    [Fact]
    public void Translate_IsNullUnaryForUnknownField_ThrowsTypedException()
    {
        var filter = new UnaryExpression(
            UnaryOperator.IsNull,
            new PropertyReference("collection_specific_field"));

        var exception = Assert.Throws<UnknownFilterFieldException>(
            () => new DuckDbSqlFilterTranslator().Translate(filter, CreateResource()));

        Assert.Equal("collection_specific_field", exception.PropertyName);
    }

    [Fact]
    public void Translate_SpatialUnknownField_ThrowsTypedException()
    {
        var filter = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("collection_specific_field"),
            new PropertyReference("geometry"));

        var exception = Assert.Throws<UnknownFilterFieldException>(
            () => new DuckDbSqlFilterTranslator().Translate(filter, CreateResource()));

        Assert.Equal("collection_specific_field", exception.PropertyName);
    }

    [Fact]
    public void Translate_DWithin_Nad27PointLayer_TransformsToWgs84BeforeSpheroid()
    {
        // NAD27 degrees are not WGS 84. The translator must shift both operands to EPSG:4326
        // before ST_Distance_Spheroid rather than measure the stored degrees on that spheroid.
        var filter = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geometry"),
            new GeometryLiteral(CreatePointWkb(-100, 40), 4267, "POINT"),
            new Literal(1000.0, LiteralType.Number));

        var result = new DuckDbSqlFilterTranslator().Translate(filter, CreateNad27PointResource());

        Assert.Contains(
            "ST_Distance_Spheroid(ST_FlipCoordinates(ST_Transform(\"geometry\", 'EPSG:4267', 'EPSG:4326', always_xy := true)), ST_FlipCoordinates(ST_Transform(ST_GeomFromWKB(",
            result.Sql,
            StringComparison.Ordinal);
        Assert.Contains(", 'EPSG:4267', 'EPSG:4326', always_xy := true)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("<= ", result.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(2227, 1200d / 3937d)]
    [InlineData(2229, 1200d / 3937d)]
    [InlineData(2223, 0.3048d)]
    [InlineData(3089, 1200d / 3937d)]
    [InlineData(3365, 1200d / 3937d)]
    [InlineData(3417, 1200d / 3937d)]
    public void Translate_DWithin_DistanceInMetersOnFootProjectedSrid_ScalesDistanceToLayerLinearUnits(int srid, double metersPerUnit)
    {
        var filter = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geometry"),
            new GeometryLiteral(CreatePointWkb(6000000, 2000000), srid, "POINT"),
            new Literal(100.0, LiteralType.Number))
        {
            DistanceInMeters = true,
        };

        var result = new DuckDbSqlFilterTranslator().Translate(filter, CreateProjectedResource(srid));

        Assert.Equal("ST_DWithin(\"geometry\", ST_GeomFromWKB($1), $2)", result.Sql);
        var boundDistance = Assert.IsType<double>(result.Parameters[1]);
        Assert.Equal(100.0 / metersPerUnit, boundDistance, precision: 9);
    }

    [Fact]
    public void Translate_DWithin_DistanceInMetersOnMetreProjectedSrid3465_DoesNotScaleToFeet()
    {
        var filter = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geometry"),
            new GeometryLiteral(CreatePointWkb(500000, 3500000), 3465, "POINT"),
            new Literal(100.0, LiteralType.Number))
        {
            DistanceInMeters = true,
        };

        var result = new DuckDbSqlFilterTranslator().Translate(filter, CreateProjectedResource(3465));

        Assert.Equal("ST_DWithin(\"geometry\", ST_GeomFromWKB($1), $2)", result.Sql);
        Assert.Equal(100.0, Assert.IsType<double>(result.Parameters[1]), precision: 9);
    }

    [Fact]
    public void Translate_DWithin_DistanceInMetersOnUnknownProjectedSrid_ThrowsNotSupported()
    {
        var filter = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geometry"),
            new GeometryLiteral(CreatePointWkb(500000, 3500000), 999999, "POINT"),
            new Literal(100.0, LiteralType.Number))
        {
            DistanceInMeters = true,
        };

        Assert.Throws<NotSupportedException>(
            () => new DuckDbSqlFilterTranslator().Translate(filter, CreateProjectedResource(999999)));
    }

    private static MetadataV2Object CreateProjectedResource(int srid)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-proj", Name = "state-plane-parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = new MetadataV2SpatialReference
                {
                    Srid = srid,
                    Crs = $"EPSG:{srid}",
                    IsGeographic = false,
                },
                GeometryType = MetadataV2GeometryType.Polygon,
                PrimaryGeometryField = "geometry",
            },
            SchemaFields =
            [
                new MetadataV2Field { Name = "geometry", Type = MetadataV2FieldType.Geometry },
            ],
        };

    private static MetadataV2Object CreateNad27PointResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-nad27", Name = "nad27-stations" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = new MetadataV2SpatialReference
                {
                    Srid = 4267,
                    Crs = "EPSG:4267",
                    IsGeographic = true,
                },
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "geometry",
            },
            SchemaFields =
            [
                new MetadataV2Field { Name = "geometry", Type = MetadataV2FieldType.Geometry },
            ],
        };

    private static byte[] CreatePointWkb(double x, double y)
    {
        var wkb = new byte[21];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1, 4), 1);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(5, 8), x);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(13, 8), y);
        return wkb;
    }

    [Fact]
    public void Translate_NestedComparisonPredicate_ParenthesizesInnerComparison()
    {
        var translator = new DuckDbSqlFilterTranslator();
        var resource = CreateResource();
        var inner = new BinaryExpression(new PropertyReference("name"), BinaryOperator.Equal, new Literal("a", LiteralType.Text));
        var flag = new Literal(true, LiteralType.Boolean);

        Assert.Equal("(\"name\" = $1) = $2", translator.Translate(new BinaryExpression(inner, BinaryOperator.Equal, flag), resource).Sql);
        Assert.Equal("$1 = (\"name\" = $2)", translator.Translate(new BinaryExpression(flag, BinaryOperator.Equal, inner), resource).Sql);
        Assert.Equal("(\"name\" IS NULL) IS NULL", translator.Translate(new UnaryExpression(UnaryOperator.IsNull, new UnaryExpression(UnaryOperator.IsNull, new PropertyReference("name"))), resource).Sql);
        Assert.Equal("(\"name\" = $1) IS NOT NULL", translator.Translate(new UnaryExpression(UnaryOperator.IsNotNull, inner), resource).Sql);
    }

    private static MetadataV2Object CreateResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            ],
        };
}

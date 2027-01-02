// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.Core.Queries.Filters.OData;
using Honua.Db.Postgres.Queries.Filters;

namespace Honua.Db.Postgres.Tests.Queries.Filters;

[global::Xunit.Trait("Tier", "Fast")]
public partial class PostgresSqlFilterTranslatorTests
{
    private readonly PostgresSqlFilterTranslator _translator = new();
    private readonly MetadataV2Object _resource;

    public PostgresSqlFilterTranslatorTests()
    {
        _resource = CreateResource();
    }

    [Theory]
    [InlineData(MetadataV2FieldType.Decimal, "::numeric")]
    [InlineData(MetadataV2FieldType.TimestampOffset, "::timestamptz")]
    public void Translate_ExactAttribute_UsesDeclaredComparisonType(MetadataV2FieldType type, string cast)
    {
        var resource = CreateResource() with { SchemaFields = [Field("exact_value", type)] };
        var result = new PostgresSqlFilterTranslator(useJsonAttributes: true)
            .Translate(new PropertyReference("exact_value"), resource);
        result.Sql.Should().Contain(cast);
        result.Sql.Should().NotContain("::double precision");
    }

    [Theory]
    [InlineData(TemporalOperator.Before)]
    [InlineData(TemporalOperator.Intersects)]
    public void Translate_OffsetTemporalPredicate_BindsExactEpochSeconds(TemporalOperator op)
    {
        var resource = CreateResource() with { SchemaFields = [Field("instant", MetadataV2FieldType.TimestampOffset)] };
        var instant = DateTimeOffset.Parse("2026-11-15T00:00:00.0000001Z", System.Globalization.CultureInfo.InvariantCulture);
        var result = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(
            new TemporalPredicate(op, new PropertyReference("instant"), new Literal(instant, LiteralType.DateTime)), resource);
        result.Parameters.Should().Equal((instant.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) / (decimal)TimeSpan.TicksPerSecond);
        result.Sql.Should().Contain("regexp_replace(").And.Contain("::numeric");
    }

    [Theory]
    [InlineData(MetadataV2FieldType.Time, "::time")]
    [InlineData(MetadataV2FieldType.TimestampOffset, "::timestamptz")]
    public void Translate_TemporalHour_ExtractsFromTemporalType(MetadataV2FieldType type, string cast)
    {
        var resource = CreateResource() with { SchemaFields = [Field("instant", type)] };
        var result = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(
            new FunctionCall("HOUR", [new PropertyReference("instant")]), resource);
        result.Sql.Should().StartWith("EXTRACT(HOUR FROM ").And.Contain(cast);
    }

    [Fact]
    public void SRV_DB_017_TimePropertyUsesExactSeconds()
    {
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);

        var result = translator.Translate(
            new BinaryExpression(new PropertyReference("event_time"), BinaryOperator.Equal,
                new Literal(new TimeOnly(8, 0), LiteralType.Text)), _resource);

        result.Sql.Should().Contain("split_part(").And.Contain("::numeric) = @p0");
        result.Parameters.Should().Equal(28800m);
        result.Sql.Should().NotContain("::timestamptz");
    }

    [Fact]
    public void SRV_DB_021_FloatPropertyComparesAtDoublePrecision()
    {
        var resource = CreateResource() with
        {
            SchemaFields = [.. CreateResource().SchemaFields, Field("ratio", MetadataV2FieldType.Float)],
        };

        var result = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(
            new BinaryExpression(new PropertyReference("ratio"), BinaryOperator.Equal,
                new Literal(0.1d, LiteralType.Number)), resource);

        result.Sql.Should().Contain("::double precision = @p0");
        result.Sql.Should().NotContain("::real");
    }

    [Theory]
    [InlineData("name", MetadataV2FieldType.String)]
    [InlineData("id", MetadataV2FieldType.String)]
    [InlineData("id", MetadataV2FieldType.BigInteger)]
    [InlineData("external_id", MetadataV2FieldType.BigInteger)]
    public void Translate_PublicIdAlongsideObjectId_UsesAttributes(string publicId, MetadataV2FieldType type)
    {
        var resource = CreateResource() with
        {
            SchemaFields =
            [
                Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
                Field(publicId, type, nullable: false, semanticRoles: ["id.primary"])
            ]
        };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);

        var result = translator.Translate(new PropertyReference(publicId), resource);

        result.Sql.Should().Contain($"\"attributes\" ->> '{publicId}'");
        result.Sql.Should().NotContain("\"objectid\"");
    }

    [Fact]
    public void Translate_LegacyIntegerIdWithoutSeparateObjectId_RetainsPhysicalAlias()
    {
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);

        var result = translator.Translate(new PropertyReference("id"), _resource);

        result.Sql.Should().Be("\"objectid\"");
    }

    [Fact]
    public void Translate_WrappedReplaceAmplificationExpression_ThrowsArgumentException()
    {
        var seed = new Literal(new string('a', 1_000), LiteralType.Text);
        var coalesce1 = new FunctionCall("COALESCE", [seed, new Literal(string.Empty, LiteralType.Text)]);
        var replace1 = new FunctionCall("REPLACE", [coalesce1, new Literal("a", LiteralType.Text), new Literal(new string('b', 256), LiteralType.Text)]);
        var coalesce2 = new FunctionCall("COALESCE", [replace1, new Literal(string.Empty, LiteralType.Text)]);
        var replace2 = new FunctionCall("REPLACE", [coalesce2, new Literal("b", LiteralType.Text), new Literal(new string('c', 256), LiteralType.Text)]);

        var act = () => _translator.Translate(replace2, _resource);

        act.Should().Throw<ArgumentException>()
            .WithMessage("*derived string exceeds the maximum length*");
    }

    [Fact]
    public void Translate_UnknownPropertyInIsNull_ThrowsUnknownFilterFieldException()
    {
        // Normalisation only resolves properties that appear in comparison-to-literal position,
        // so for an IS NULL (and every other non-comparison shape) translation is the first place
        // an undeclared property is detected at all. Throwing the plain base type would make
        // FilterExpressionService report an untyped failure, and a multi-collection STAC search
        // would answer 400 instead of skipping the collection that lacks the field.
        var isNull = new UnaryExpression(UnaryOperator.IsNull, new PropertyReference("collection_specific_field"));

        var translate = () => _translator.Translate(isNull, _resource);

        translate.Should().Throw<UnknownFilterFieldException>()
            .Which.Should().BeAssignableTo<ArgumentException>(
                "existing catch sites filter on ArgumentException and must keep working");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Translate_UnknownPropertyInSpatialPredicate_ThrowsUnknownFilterFieldException(bool geodesic)
    {
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("collection_specific_field"),
            new PropertyReference("geometry"))
        {
            Geodesic = geodesic,
        };

        var translate = () => _translator.Translate(spatial, _resource);

        translate.Should().Throw<UnknownFilterFieldException>()
            .Which.PropertyName.Should().Be("collection_specific_field");
    }

    [Fact]
    public void Translate_PropertyReference_ReturnsFieldName()
    {
        // Arrange
        var property = new PropertyReference("name");

        // Act
        var result = _translator.Translate(property, _resource);

        // Assert
        result.Sql.Should().Be("\"name\"");
        result.Parameters.Should().BeEmpty();
    }

    [Fact]
    public void Translate_Literal_ReturnsParameterizedValue()
    {
        // Arrange
        var literal = new Literal("John", LiteralType.Text);

        // Act
        var result = _translator.Translate(literal, _resource);

        // Assert
        result.Sql.Should().Be("@p0");
        result.Parameters.Should().HaveCount(1);
        result.Parameters[0].Should().Be("John");
    }

    [Fact]
    public void Translate_NullLiteral_EmitsSqlNullWithoutUntypedParameter()
    {
        var expression = new UnaryExpression(
            UnaryOperator.IsNull,
            new Literal(null, LiteralType.Null));

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be("NULL IS NULL");
        result.Parameters.Should().BeEmpty();
    }

    [Fact]
    public void Translate_SubstringWithWidenedLongOffset_ClampsBeforeIntegerCast()
    {
        var expression = new BinaryExpression(
            new FunctionCall("SUBSTRING", [new PropertyReference("name"), new Literal(2147483648L, LiteralType.Number)]),
            BinaryOperator.Equal,
            new Literal("x", LiteralType.Text));

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be("SUBSTRING(\"name\", GREATEST(LEAST((@p0)::numeric, 2147483647), -2147483648)::int) = @p1");
        result.Parameters.Should().Equal(2147483648L, "x");
    }

    [Fact]
    public void Translate_BinaryComparison_ReturnsCorrectSQL()
    {
        // Arrange
        var left = new PropertyReference("age");
        var right = new Literal(25, LiteralType.Number);
        var comparison = new BinaryExpression(left, BinaryOperator.GreaterThanOrEqual, right);

        // Act
        var result = _translator.Translate(comparison, _resource);

        // Assert
        result.Sql.Should().Be("\"age\" >= @p0");
        result.Parameters.Should().HaveCount(1);
        result.Parameters[0].Should().Be(25);
    }

    [Fact]
    public void Translate_LogicalAnd_ReturnsCorrectSQL()
    {
        // Arrange
        var left = new BinaryExpression(
            new PropertyReference("age"),
            BinaryOperator.GreaterThanOrEqual,
            new Literal(18, LiteralType.Number));

        var right = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.Like,
            new Literal("John%", LiteralType.Text));

        var andExpr = new BinaryExpression(left, BinaryOperator.And, right);

        // Act
        var result = _translator.Translate(andExpr, _resource);

        // Assert
        result.Sql.Should().Be("(\"age\" >= @p0 AND \"name\" LIKE @p1)");
        result.Parameters.Should().HaveCount(2);
        result.Parameters[0].Should().Be(18);
        result.Parameters[1].Should().Be("John%");
    }

    [Fact]
    public void Translate_NotExpression_ReturnsCorrectSQL()
    {
        // Arrange
        var inner = new BinaryExpression(
            new PropertyReference("active"),
            BinaryOperator.Equal,
            new Literal(true, LiteralType.Boolean));

        var notExpr = new UnaryExpression(UnaryOperator.Not, inner);

        // Act
        var result = _translator.Translate(notExpr, _resource);

        // Assert
        result.Sql.Should().Be("NOT (\"active\" = @p0)");
        result.Parameters.Should().HaveCount(1);
        result.Parameters[0].Should().Be(true);
    }

    [Fact]
    public void Translate_IsNull_ReturnsCorrectSQL()
    {
        // Arrange
        var isNull = new UnaryExpression(UnaryOperator.IsNull, new PropertyReference("description"));

        // Act
        var result = _translator.Translate(isNull, _resource);

        // Assert
        result.Sql.Should().Be("\"description\" IS NULL");
        result.Parameters.Should().BeEmpty();
    }

    [Fact]
    public void Translate_IsNotNull_ReturnsCorrectSQL()
    {
        // Arrange
        var isNotNull = new UnaryExpression(UnaryOperator.IsNotNull, new PropertyReference("description"));

        // Act
        var result = _translator.Translate(isNotNull, _resource);

        // Assert
        result.Sql.Should().Be("\"description\" IS NOT NULL");
        result.Parameters.Should().BeEmpty();
    }

    [Fact]
    public void Translate_InClause_ReturnsCorrectSQL()
    {
        // Arrange
        var valueList = new ValueList([
            new Literal("active", LiteralType.Text),
            new Literal("pending", LiteralType.Text),
            new Literal("completed", LiteralType.Text)
        ]);

        var inClause = new BinaryExpression(
            new PropertyReference("status"),
            BinaryOperator.In,
            valueList);

        // Act
        var result = _translator.Translate(inClause, _resource);

        // Assert
        result.Sql.Should().Be("\"status\" IN (@p0, @p1, @p2)");
        result.Parameters.Should().HaveCount(3);
        result.Parameters[0].Should().Be("active");
        result.Parameters[1].Should().Be("pending");
        result.Parameters[2].Should().Be("completed");
    }

    [Fact]
    public void Translate_InClause_WithEmptyValueList_ReturnsFalseWithoutParameters()
    {
        // Arrange
        var inClause = new BinaryExpression(
            new PropertyReference("status"),
            BinaryOperator.In,
            new ValueList([]));

        // Act
        var result = _translator.Translate(inClause, _resource);

        // Assert
        result.Sql.Should().Be("FALSE");
        result.Parameters.Should().BeEmpty();
    }

    [Fact]
    public void Translate_NotInClause_WithEmptyValueList_ReturnsTrueWithoutParameters()
    {
        // Arrange
        var notInClause = new BinaryExpression(
            new PropertyReference("status"),
            BinaryOperator.NotIn,
            new ValueList([]));

        // Act
        var result = _translator.Translate(notInClause, _resource);

        // Assert
        result.Sql.Should().Be("TRUE");
        result.Parameters.Should().BeEmpty();
    }

    [Fact]
    public void Translate_SpatialPredicate_ReturnsCorrectSQL()
    {
        // Arrange
        var wkb = new byte[] { 1, 2, 3, 4 }; // Mock WKB data
        var geometry = new GeometryLiteral(wkb, 4326, "POINT(1 2)");
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            geometry);

        // Act
        var result = _translator.Translate(spatial, _resource);

        // Assert
        result.Sql.Should().Be("ST_Intersects(\"geom\"::geometry, ST_GeomFromWKB(@p0, @p1))");
        result.Parameters.Should().HaveCount(2);
        result.Parameters[0].Should().BeEquivalentTo(wkb);
        result.Parameters[1].Should().Be(4326);
    }

    [Fact]
    public void Translate_SpatialDistancePredicate_ReturnsCorrectSQL()
    {
        // Arrange
        var wkb = new byte[] { 1, 2, 3, 4 };
        var geometry = new GeometryLiteral(wkb, 4326, "POINT(1 2)");
        var distance = new Literal(100, LiteralType.Number);
        var spatial = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geom"),
            geometry,
            distance);

        // Act
        var result = _translator.Translate(spatial, _resource);

        // Assert
        result.Sql.Should().StartWith("((");
        result.Sql.Should().Contain("\"geom\"::geometry &&");
        result.Sql.Should().EndWith(" AND ST_DWithin(\"geom\"::geometry::geography, ST_GeomFromWKB(@p0, @p1)::geography, @p2))");
        result.Parameters.Should().HaveCount(3);
        result.Parameters[2].Should().Be(100);
    }

    [Fact]
    public void Translate_SpatialDistancePredicate_WithNonWgs84GeographicLayer_TransformsToWgs84()
    {
        // Arrange
        var resource = CreateResource(new MetadataV2SpatialReference
        {
            Srid = 4269,
            Crs = "EPSG:4269",
            IsGeographic = true,
        });
        var wkb = new byte[] { 1, 2, 3, 4 };
        var geometry = new GeometryLiteral(wkb, 4269, "POINT(1 2)");
        var distance = new Literal(100, LiteralType.Number);
        var spatial = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geom"),
            geometry,
            distance);

        // Act
        var result = _translator.Translate(spatial, resource);

        // Assert
        result.Sql.Should().StartWith("(");
        result.Sql.Should().Contain("\"geom\"::geometry &&");
        result.Sql.Should().EndWith(" AND ST_DWithin(ST_Transform(\"geom\"::geometry, 4326)::geography, ST_Transform(ST_GeomFromWKB(@p0, @p1), 4326)::geography, @p2))");
        result.Parameters.Should().HaveCount(3);
        result.Parameters[2].Should().Be(100);
    }

    [Theory]
    [InlineData(SpatialOperator.DWithin, "ST_DWithin(")]
    [InlineData(SpatialOperator.Beyond, "ST_Distance(")]
    public void Translate_GeodesicDistancePredicate_OnProjectedLayer_MeasuresOnTheEllipsoid(SpatialOperator spatialOperator, string measure)
    {
        var resource = CreateResource(new MetadataV2SpatialReference
        {
            Srid = 3857,
            Crs = "EPSG:3857",
            IsGeographic = false,
        });
        var spatial = new SpatialDistancePredicate(
            spatialOperator,
            new PropertyReference("geom"),
            new GeometryLiteral([1, 2, 3, 4], 4326, "POINT(1 2)"),
            new Literal(100, LiteralType.Number))
        {
            DistanceInMeters = true,
            Geodesic = true,
        };

        var result = _translator.Translate(spatial, resource);

        result.Sql.Should().StartWith($"{measure}ST_Transform(\"geom\"::geometry, 4326)::geography, ST_GeomFromWKB(@p0, @p1)::geography");
        result.Sql.Should().NotContain("3857", "a WGS 84 literal must not round-trip through the Mercator clamp")
            .And.NotContain("&&");
    }

    [Fact]
    public void Translate_GeodesicIntersects_OnGeographicLayer_UsesGeographyCasts()
    {
        // OData geo.intersects (Geodesic=true) over an Edm.Geography layer must
        // evaluate on the ellipsoid, not in planar degree space.
        var wkb = new byte[] { 1, 2, 3, 4 };
        var geometry = new GeometryLiteral(wkb, 4326, "POLYGON((0 0, 1 0, 1 1, 0 0))");
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            geometry)
        {
            Geodesic = true
        };

        var result = _translator.Translate(spatial, _resource);

        result.Sql.Should().Be("ST_Intersects(\"geom\"::geometry::geography, ST_GeomFromWKB(@p0, @p1)::geography)");
        result.Parameters.Should().HaveCount(2);
    }

    [Fact]
    public void Translate_GeodesicIntersects_OnProjectedLayer_KeepsPlanarSemantics()
    {
        // Geodesic routing is gated on a geographic layer context; projected layers
        // stay planar even for OData-originated predicates.
        var resource = CreateResource(new MetadataV2SpatialReference
        {
            Srid = 3857,
            Crs = "EPSG:3857",
            IsGeographic = false,
        });
        var wkb = new byte[] { 1, 2, 3, 4 };
        var geometry = new GeometryLiteral(wkb, 3857, "POINT(1 2)");
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            geometry)
        {
            Geodesic = true
        };

        var result = _translator.Translate(spatial, resource);

        result.Sql.Should().Be("ST_Intersects(\"geom\"::geometry, ST_GeomFromWKB(@p0, @p1))");
    }

    [Fact]
    public void Translate_SpatialDistance_ContextNotGeographicButGeodesicSafeSrid_UsesGeographyFallback()
    {
        // Fallback path: when the resource carries no explicit IsGeographic flag, the
        // translator routes ::geography casts for SRIDs on the narrow geodesic-safe bucket. ETRS89
        // (4258) is geodesic-safe, so DWithin transforms to WGS84 and evaluates on the ellipsoid.
        var resource = CreateResource(new MetadataV2SpatialReference
        {
            Srid = 4258,
            Crs = "EPSG:4258",
            IsGeographic = false,
        });
        var wkb = new byte[] { 1, 2, 3, 4 };
        var geometry = new GeometryLiteral(wkb, 4258, "POINT(1 2)");
        var distance = new Literal(100, LiteralType.Number);
        var spatial = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geom"),
            geometry,
            distance);

        var result = _translator.Translate(spatial, resource);

        result.Sql.Should().StartWith("(");
        result.Sql.Should().Contain("\"geom\"::geometry &&");
        result.Sql.Should().EndWith(" AND ST_DWithin(ST_Transform(\"geom\"::geometry, 4326)::geography, ST_Transform(ST_GeomFromWKB(@p0, @p1), 4326)::geography, @p2))");
    }

    [Fact]
    public void Translate_SpatialDistance_ContextNotGeographicSweref99_KeepsPlanarFallback()
    {
        var context = FilterTranslationContext.FromColumns(
            [
                new FilterTranslationContext.ContextField("id", MetadataV2FieldType.Integer, IsGeometry: false, IsPrimaryKey: true),
                new FilterTranslationContext.ContextField("geom", MetadataV2FieldType.Geometry, IsGeometry: true, IsPrimaryKey: false),
            ],
            primaryKeyName: "id",
            geometryColumnName: "geom",
            wkid: 4619,
            geometryType: GeometryType.Point,
            resourceName: "TestLayer",
            isGeographic: false);
        var wkb = new byte[] { 1, 2, 3, 4 };
        var geometry = new GeometryLiteral(wkb, 4619, "POINT(1 2)");
        var distance = new Literal(100, LiteralType.Number);
        var spatial = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geom"),
            geometry,
            distance);

        var result = _translator.Translate(spatial, context);

        result.Sql.Should().Be("ST_DWithin(\"geom\"::geometry, ST_GeomFromWKB(@p0, @p1), @p2)");
    }

    [Fact]
    public void Translate_PlanarIntersects_OnGeographicLayer_KeepsPlanarSemantics()
    {
        // CQL2/FES predicates never carry the Geodesic flag: the CITE-validated
        // planar-in-CRS translation must be byte-for-byte unchanged on the same layer.
        var wkb = new byte[] { 1, 2, 3, 4 };
        var geometry = new GeometryLiteral(wkb, 4326, "POINT(1 2)");
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            geometry);

        var result = _translator.Translate(spatial, _resource);

        result.Sql.Should().Be("ST_Intersects(\"geom\"::geometry, ST_GeomFromWKB(@p0, @p1))");
    }

    [Fact]
    public void Translate_GeodesicContains_OnGeographicLayer_KeepsPlanarSemantics()
    {
        // PostGIS geography supports no Contains/Within/Crosses/Touches/Overlaps;
        // only Intersects routes through the geography path.
        var wkb = new byte[] { 1, 2, 3, 4 };
        var geometry = new GeometryLiteral(wkb, 4326, "POINT(1 2)");
        var spatial = new SpatialPredicate(
            SpatialOperator.Contains,
            new PropertyReference("geom"),
            geometry)
        {
            Geodesic = true
        };

        var result = _translator.Translate(spatial, _resource);

        result.Sql.Should().Be("ST_Contains(\"geom\"::geometry, ST_GeomFromWKB(@p0, @p1))");
    }

    [Theory]
    [InlineData("T********")]
    [InlineData("x' ; DROP TABLE features --")]
    public void Translate_StaRelate_BindsGeometryAndPattern(string pattern)
    {
        var wkb = new byte[] { 1, 2, 3, 4 };
        var function = new FunctionCall("st_relate", new FilterExpression[]
        {
            new PropertyReference("geom"),
            new GeometryLiteral(wkb, 4326, "POINT(1 2)"),
            new Literal(pattern, LiteralType.Text)
        });

        var result = _translator.Translate(function, _resource);

        result.Sql.Should().Be("ST_Relate(\"geom\"::geometry, ST_GeomFromWKB(@p0, @p1), @p2)");
        result.Parameters.Should().HaveCount(3);
        result.Parameters[0].Should().BeSameAs(wkb);
        result.Parameters[1].Should().Be(4326);
        result.Parameters[2].Should().Be(pattern);
        result.Sql.Should().NotContain(pattern);
    }

    [Fact]
    public void Translate_StaRelate_TransformsLiteralToResourceCrs()
    {
        var resource = CreateResource(new MetadataV2SpatialReference
        {
            Srid = 3857,
            Crs = "EPSG:3857",
            IsGeographic = false,
        });
        var function = new FunctionCall("ST_RELATE", new FilterExpression[]
        {
            new PropertyReference("geom"),
            new GeometryLiteral(new byte[] { 1, 2, 3, 4 }, 4326, "POINT(1 2)"),
            new Literal("T********", LiteralType.Text)
        });

        var result = _translator.Translate(function, resource);

        AssertGeographicLiteralClampedBeforeWebMercator(result.Sql, targetSrid: 3857);
        result.Sql.Should().StartWith("ST_Relate(\"geom\"::geometry, ST_Transform(");
        result.Sql.Should().EndWith(", 3857), @p2)");
        result.Parameters[1].Should().Be(4326);
    }

    [Fact]
    public void Translate_Intersects_GeographicWorldPolygonIntoWebMercator_ClampsBeforeTransform()
    {
        var resource = CreateResource(new MetadataV2SpatialReference
        {
            Srid = 3857,
            Crs = "EPSG:3857",
            IsGeographic = false,
        });
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            new GeometryLiteral(
                [1, 2, 3, 4],
                4326,
                "POLYGON((-180 -90,180 -90,180 90,-180 90,-180 -90))"));

        var result = _translator.Translate(spatial, resource);

        result.Sql.Should().StartWith("ST_Intersects(\"geom\"::geometry, ST_Transform(");
        AssertGeographicLiteralClampedBeforeWebMercator(result.Sql, targetSrid: 3857);
        result.Parameters[1].Should().Be(4326);
    }

    [Fact]
    public void Translate_Intersects_GeographicLiteralIntoNonMercator_DoesNotClamp()
    {
        var resource = CreateResource(new MetadataV2SpatialReference
        {
            Srid = 4269,
            Crs = "EPSG:4269",
            IsGeographic = true,
        });
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            new GeometryLiteral([1, 2, 3, 4], 4326, "POINT(1 2)"));

        var result = _translator.Translate(spatial, resource);

        result.Sql.Should().Be("ST_Intersects(\"geom\"::geometry, ST_Transform(ST_GeomFromWKB(@p0, @p1), 4269))");
        result.Sql.Should().NotContain("ST_ClipByBox2D");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void Translate_StaRelate_WrongArgumentCount_Throws(int argumentCount)
    {
        var function = new FunctionCall("ST_RELATE",
            Enumerable.Repeat<FilterExpression>(new PropertyReference("geom"), argumentCount).ToArray());

        var action = () => _translator.Translate(function, _resource);

        action.Should().Throw<ArgumentException>().WithMessage("ST_RELATE requires three arguments");
    }

    [Fact]
    public void Translate_StaRelate_NonGeometryProperty_Throws()
    {
        var function = new FunctionCall("ST_RELATE", new FilterExpression[]
        {
            new PropertyReference("name"),
            new PropertyReference("geom"),
            new Literal("T********", LiteralType.Text)
        });

        var action = () => _translator.Translate(function, _resource);

        action.Should().Throw<ArgumentException>().WithMessage("Field 'name' is not a geometry field");
    }

    [Fact]
    public void Translate_GeoLengthFunction_UsesGeographyLength()
    {
        // OData geo.length: geodesic meters via geography, mirroring GEODISTANCE and
        // distinct from the planar CQL2/OGC ST_LENGTH translation.
        var function = new FunctionCall("GEOLENGTH", new FilterExpression[]
        {
            new PropertyReference("geom")
        });

        var result = _translator.Translate(function, _resource);

        result.Sql.Should().Be("ST_Length(\"geom\"::geometry::geography)");
        result.Parameters.Should().BeEmpty();
    }

    [Fact]
    public void Translate_GeoLengthFunction_WrongArgumentCount_Throws()
    {
        var function = new FunctionCall("GEOLENGTH", new FilterExpression[]
        {
            new PropertyReference("geom"),
            new PropertyReference("geom")
        });

        var action = () => _translator.Translate(function, _resource);

        action.Should().Throw<ArgumentException>()
            .WithMessage("*GEOLENGTH*one argument*");
    }

    [Fact]
    public void Translate_StLengthFunction_KeepsPlanarLength()
    {
        // The CQL2/OGC planar length function is unchanged by the OData GEOLENGTH case.
        var function = new FunctionCall("ST_LENGTH", new FilterExpression[]
        {
            new PropertyReference("geom")
        });

        var result = _translator.Translate(function, _resource);

        result.Sql.Should().Be("ST_Length(\"geom\"::geometry)");
    }

    [Fact]
    public void Translate_StDistanceAndStBufferWithGeometryLiteral_TranslatesGeometryLiteralArguments()
    {
        var wkb = new byte[] { 1, 2, 3, 4 };
        var pointLiteral = new GeometryLiteral(wkb, 4326, "POINT(10 20)");
        var distanceComparison = new BinaryExpression(
            new FunctionCall("ST_DISTANCE", [new PropertyReference("geom"), pointLiteral]),
            BinaryOperator.LessThan,
            new Literal(100, LiteralType.Number));

        var distanceResult = _translator.Translate(distanceComparison, _resource);

        distanceResult.Sql.Should().Be("ST_Distance(\"geom\"::geometry, ST_GeomFromWKB(@p0, @p1)) < @p2");
        distanceResult.Parameters.Should().Equal(wkb, 4326, 100);

        var buffered = new FunctionCall("ST_BUFFER", [pointLiteral, new Literal(50, LiteralType.Number)]);
        var bufferResult = _translator.Translate(buffered, _resource);

        bufferResult.Sql.Should().Be("ST_Buffer(ST_GeomFromWKB(@p0, @p1), @p2)");
        bufferResult.Parameters.Should().Equal(wkb, 4326, 50);
    }

    [Fact]
    public void Translate_ArithmeticExpression_ReturnsCorrectSQL()
    {
        // Arrange
        var arithmetic = new BinaryExpression(
            new PropertyReference("age"),
            BinaryOperator.Add,
            new Literal(1, LiteralType.Number));

        // Act
        var result = _translator.Translate(arithmetic, _resource);

        // Assert
        result.Sql.Should().Be("(\"age\" + @p0)");
        result.Parameters.Should().ContainSingle();
    }

    [Fact]
    public void Translate_DivOperator_UsesTruncation()
    {
        // Arrange
        var arithmetic = new BinaryExpression(
            new PropertyReference("age"),
            BinaryOperator.Div,
            new Literal(2, LiteralType.Number));

        // Act
        var result = _translator.Translate(arithmetic, _resource);

        // Assert
        result.Sql.Should().Be("TRUNC((\"age\") / (@p0))");
    }

    [Fact]
    public void Translate_PowerOperator_UsesPowerFunction()
    {
        // Arrange
        var arithmetic = new BinaryExpression(
            new PropertyReference("age"),
            BinaryOperator.Power,
            new Literal(2, LiteralType.Number));

        // Act
        var result = _translator.Translate(arithmetic, _resource);

        // Assert
        result.Sql.Should().Be("POWER(\"age\", @p0)");
    }

    [Fact]
    public void Translate_TemporalPredicate_ReturnsCorrectSQL()
    {
        // Arrange
        var interval = new IntervalLiteral(
            new Literal(new DateTimeOffset(2023, 01, 01, 0, 0, 0, TimeSpan.Zero), LiteralType.DateTime),
            new Literal(new DateTimeOffset(2023, 12, 31, 0, 0, 0, TimeSpan.Zero), LiteralType.DateTime));

        var predicate = new TemporalPredicate(
            TemporalOperator.Intersects,
            new PropertyReference("timestamp"),
            interval);

        // Act
        var result = _translator.Translate(predicate, _resource);

        // Assert
        result.Sql.Should().Be("NOT (\"timestamp\" < @p0 OR \"timestamp\" > @p1)");
        result.Parameters.Should().HaveCount(2);
    }

    [Fact]
    public void Translate_TemporalBeforeWithPeriod_UsesOnlyPeriodStartParameter()
    {
        var start = new DateTimeOffset(2023, 01, 10, 0, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2023, 01, 31, 0, 0, 0, TimeSpan.Zero);
        var interval = new IntervalLiteral(
            new Literal(start, LiteralType.DateTime),
            new Literal(end, LiteralType.DateTime));
        var predicate = new TemporalPredicate(
            TemporalOperator.Before,
            new PropertyReference("timestamp"),
            interval);

        var result = _translator.Translate(predicate, _resource);

        result.Sql.Should().Be("\"timestamp\" < @p0");
        result.Parameters.Should().ContainSingle().Which.Should().Be(start);
    }

    [Fact]
    public void Translate_TemporalAfterWithPeriod_UsesOnlyPeriodEndParameter()
    {
        var start = new DateTimeOffset(2023, 01, 01, 0, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2023, 01, 10, 0, 0, 0, TimeSpan.Zero);
        var interval = new IntervalLiteral(
            new Literal(start, LiteralType.DateTime),
            new Literal(end, LiteralType.DateTime));
        var predicate = new TemporalPredicate(
            TemporalOperator.After,
            new PropertyReference("timestamp"),
            interval);

        var result = _translator.Translate(predicate, _resource);

        result.Sql.Should().Be("\"timestamp\" > @p0");
        result.Parameters.Should().ContainSingle().Which.Should().Be(end);
    }

    [Fact]
    public void Translate_TemporalPredicateOnTimeOnlyField_ThrowsArgumentException()
    {
        var interval = new IntervalLiteral(
            new Literal(new DateTimeOffset(2024, 01, 01, 0, 0, 0, TimeSpan.Zero), LiteralType.DateTime),
            new Literal(new DateTimeOffset(2024, 12, 31, 23, 59, 59, TimeSpan.Zero), LiteralType.DateTime));

        var predicate = new TemporalPredicate(
            TemporalOperator.During,
            new PropertyReference("event_time"),
            interval);

        var action = () => _translator.Translate(predicate, _resource);

        action.Should().Throw<ArgumentException>()
            .WithMessage("*event_time*time-only field*");
    }

    [Fact]
    public void Translate_ArrayPredicate_ReturnsCorrectSQL()
    {
        // Arrange
        var array = new ArrayLiteral([
            new Literal("a", LiteralType.Text),
            new Literal("b", LiteralType.Text)
        ]);

        var predicate = new ArrayPredicate(
            ArrayOperator.Contains,
            new PropertyReference("tags"),
            array);

        // Act
        var result = _translator.Translate(predicate, _resource);

        // Assert — default translator uses physical column mode (useJsonAttributes: false).
        result.Sql.Should().Be("\"tags\"::jsonb @> @p0::jsonb");
    }

    [Fact]
    public void Translate_ArrayPredicateOnUnknownField_ThrowsUnknownFilterFieldException()
    {
        var predicate = new ArrayPredicate(
            ArrayOperator.Contains,
            new PropertyReference("collection_specific_tags"),
            new ArrayLiteral([new Literal("x", LiteralType.Text)]));

        var translate = () => _translator.Translate(predicate, _resource);

        translate.Should().Throw<UnknownFilterFieldException>()
            .Which.PropertyName.Should().Be("collection_specific_tags");
    }

    [Fact]
    public void Translate_ArrayPredicateOnKnownNonJsonField_ThrowsArgumentException()
    {
        var predicate = new ArrayPredicate(
            ArrayOperator.Contains,
            new PropertyReference("name"),
            new ArrayLiteral([new Literal("x", LiteralType.Text)]));

        var translate = () => _translator.Translate(predicate, _resource);

        translate.Should().ThrowExactly<ArgumentException>()
            .WithMessage("*name*not JSON*");
    }

    [Fact]
    public void Translate_TemporalPredicateOnAttributeBackedTimestampField_UsesAttributesJsonPath()
    {
        // Schema fields named created_at or updated_at live in managed tables’ JSONB
        // attributes. Resolve them through the schema rather than physical columns.
        var jsonTranslator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var resource = CreateResource() with
        {
            SchemaFields = [.. CreateResource().SchemaFields, Field("created_at", MetadataV2FieldType.DateTime)],
        };

        var predicate = new TemporalPredicate(
            TemporalOperator.After,
            new PropertyReference("created_at"),
            new Literal(new DateTimeOffset(2024, 01, 01, 0, 0, 0, TimeSpan.Zero), LiteralType.DateTime));

        var result = jsonTranslator.Translate(predicate, resource);

        result.Sql.Should().Contain("\"attributes\" ->> 'created_at'");
        result.Sql.Should().NotContain("\"created_at\"");
    }

    [Fact]
    public void Translate_TemporalPredicateOnAttributeBackedDateField_EmitsEpochAwareCast()
    {
        var jsonTranslator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var resource = CreateResource() with
        {
            SchemaFields = [.. CreateResource().SchemaFields, Field("event_date", MetadataV2FieldType.DateTime)],
        };

        var predicate = new TemporalPredicate(
            TemporalOperator.After,
            new PropertyReference("event_date"),
            new Literal(new DateTimeOffset(2024, 01, 01, 0, 0, 0, TimeSpan.Zero), LiteralType.DateTime));

        var result = jsonTranslator.Translate(predicate, resource);

        result.Sql.Should().Contain("to_timestamp");
        result.Sql.Should().Contain("::double precision / 1000.0");
        result.Sql.Should().Contain("::timestamptz");
        result.Sql.Should().Contain("~ '^-?[0-9]+$'");
    }

    [Fact]
    public void Translate_TemporalPredicateOnUndefinedField_ThrowsArgumentException()
    {
        // T_BEFORE(updated_at, ...) without an updated_at queryable must raise
        // ArgumentException for a client error rather than emit an invalid column reference.
        var jsonTranslator = new PostgresSqlFilterTranslator(useJsonAttributes: true);

        var predicate = new TemporalPredicate(
            TemporalOperator.Before,
            new PropertyReference("updated_at"),
            new Literal(new DateTimeOffset(2024, 12, 31, 23, 59, 59, TimeSpan.Zero), LiteralType.DateTime));

        var action = () => jsonTranslator.Translate(predicate, _resource);

        action.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Translate_ComparisonOnUpdatedSystemAlias_MapsToUpdatedAtColumn()
    {
        // The OData $deltatoken "changed since" predicate targets the reserved
        // audit-trail system alias "updated", which must resolve to the bare
        // physical "updated_at" column on managed feature tables. Mapping the alias
        // to a bare "updated" column, which does not exist (migration 001 defines
        // created_at/updated_at), drops the delta filter.
        var jsonTranslator = new PostgresSqlFilterTranslator(useJsonAttributes: true);

        var predicate = new BinaryExpression(
            new PropertyReference("updated"),
            BinaryOperator.GreaterThan,
            new Literal(new DateTimeOffset(2024, 01, 01, 0, 0, 0, TimeSpan.Zero), LiteralType.DateTime));

        var result = jsonTranslator.Translate(predicate, _resource);

        result.Sql.Should().Contain("\"updated_at\"");
        result.Sql.Should().NotContain("\"attributes\"");
    }

    [Fact]
    public void Translate_ComparisonOnCreatedSystemAlias_MapsToCreatedAtColumn()
    {
        // Companion to the "updated" alias: the reserved "created" alias resolves
        // to the bare physical "created_at" column, not a JSONB attributes path.
        var jsonTranslator = new PostgresSqlFilterTranslator(useJsonAttributes: true);

        var predicate = new BinaryExpression(
            new PropertyReference("created"),
            BinaryOperator.LessThanOrEqual,
            new Literal(new DateTimeOffset(2024, 12, 31, 0, 0, 0, TimeSpan.Zero), LiteralType.DateTime));

        var result = jsonTranslator.Translate(predicate, _resource);

        result.Sql.Should().Contain("\"created_at\"");
        result.Sql.Should().NotContain("\"attributes\"");
    }

    [Fact]
    public void Translate_ComparisonOnUpdatedAlias_WhenResourceDeclaresQueryable_UsesAttributesJsonPath()
    {
        // Guard: if the resource explicitly declares a queryable named "updated",
        // it is resolved through the schema as a JSONB attribute (not the system
        // column), preserving the schema-resolution contract.
        var jsonTranslator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var resource = CreateResource() with
        {
            SchemaFields = [.. CreateResource().SchemaFields, Field("updated", MetadataV2FieldType.DateTime)],
        };

        var predicate = new BinaryExpression(
            new PropertyReference("updated"),
            BinaryOperator.GreaterThan,
            new Literal(new DateTimeOffset(2024, 01, 01, 0, 0, 0, TimeSpan.Zero), LiteralType.DateTime));

        var result = jsonTranslator.Translate(predicate, resource);

        result.Sql.Should().Contain("\"attributes\" ->> 'updated'");
        result.Sql.Should().NotContain("\"updated_at\"");
    }

    [Fact]
    public void Translate_ArrayPredicateOnJsonField_WithJsonAttributes_ReturnsAttributesJsonPath()
    {
        // Regression coverage for the CQL2-text array operators (A_CONTAINS /
        // A_OVERLAPS) over a JSON-backed attribute field in the OGC pipeline mode.
        var jsonTranslator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var array = new ArrayLiteral([
            new Literal("red", LiteralType.Text),
            new Literal("blue", LiteralType.Text)
        ]);

        var predicate = new ArrayPredicate(
            ArrayOperator.Contains,
            new PropertyReference("tags"),
            array);

        var result = jsonTranslator.Translate(predicate, _resource);

        result.Sql.Should().Be("(\"attributes\" -> 'tags') @> @p0::jsonb");
    }

    [Fact]
    public void Translate_CaseInsensitiveFunction_ReturnsLoweredSQL()
    {
        // Arrange
        var function = new FunctionCall("CASEI", [new PropertyReference("name")]);

        // Act
        var result = _translator.Translate(function, _resource);

        // Assert
        result.Sql.Should().Be("LOWER(\"name\")");
    }

    [Theory]
    [InlineData(BinaryOperator.Equal, "=")]
    [InlineData(BinaryOperator.NotEqual, "<>")]
    [InlineData(BinaryOperator.LessThan, "<")]
    [InlineData(BinaryOperator.LessThanOrEqual, "<=")]
    [InlineData(BinaryOperator.GreaterThan, ">")]
    [InlineData(BinaryOperator.GreaterThanOrEqual, ">=")]
    [InlineData(BinaryOperator.Like, "LIKE")]
    [InlineData(BinaryOperator.NotLike, "NOT LIKE")]
    public void Translate_BinaryOperators_ReturnsCorrectSQL(BinaryOperator op, string expectedSql)
    {
        // Arrange
        var binary = new BinaryExpression(
            new PropertyReference("field"),
            op,
            new Literal("value", LiteralType.Text));

        // Act
        var result = _translator.Translate(binary, _resource);

        // Assert
        result.Sql.Should().Contain(expectedSql);
    }

    [Theory]
    [InlineData(SpatialOperator.Intersects, "ST_Intersects")]
    [InlineData(SpatialOperator.Contains, "ST_Contains")]
    [InlineData(SpatialOperator.Within, "ST_Within")]
    [InlineData(SpatialOperator.Crosses, "ST_Crosses")]
    [InlineData(SpatialOperator.Touches, "ST_Touches")]
    [InlineData(SpatialOperator.Overlaps, "ST_Overlaps")]
    [InlineData(SpatialOperator.Disjoint, "ST_Disjoint")]
    [InlineData(SpatialOperator.Equals, "ST_Equals")]
    public void Translate_SpatialOperators_ReturnsCorrectFunction(SpatialOperator op, string expectedFunction)
    {
        // Arrange
        var wkb = new byte[] { 1, 2, 3, 4 };
        var geometry = new GeometryLiteral(wkb, 4326, "POINT(1 2)");
        var spatial = new SpatialPredicate(op, new PropertyReference("geom"), geometry);

        // Act
        var result = _translator.Translate(spatial, _resource);

        // Assert
        result.Sql.Should().StartWith(expectedFunction);
    }

    [Fact]
    public void Translate_UnknownField_ThrowsArgumentException()
    {
        // Arrange
        var unknownField = new PropertyReference("unknown_field");

        // Act & Assert
        var action = () => _translator.Translate(unknownField, _resource);
        action.Should().Throw<ArgumentException>()
            .WithMessage("*unknown_field*not found*");
    }

    [Fact]
    public void Translate_ComplexNestedExpression_ReturnsCorrectSQL()
    {
        // Arrange
        // (age >= 18 AND name LIKE 'John%') OR (city = 'Seattle' AND active = TRUE)
        var left = new BinaryExpression(
            new BinaryExpression(
                new PropertyReference("age"),
                BinaryOperator.GreaterThanOrEqual,
                new Literal(18, LiteralType.Number)),
            BinaryOperator.And,
            new BinaryExpression(
                new PropertyReference("name"),
                BinaryOperator.Like,
                new Literal("John%", LiteralType.Text)));

        var right = new BinaryExpression(
            new BinaryExpression(
                new PropertyReference("description"),
                BinaryOperator.Equal,
                new Literal("Seattle", LiteralType.Text)),
            BinaryOperator.And,
            new BinaryExpression(
                new PropertyReference("active"),
                BinaryOperator.Equal,
                new Literal(true, LiteralType.Boolean)));

        var orExpr = new BinaryExpression(left, BinaryOperator.Or, right);

        // Act
        var result = _translator.Translate(orExpr, _resource);

        // Assert
        result.Sql.Should().Be("((\"age\" >= @p0 AND \"name\" LIKE @p1) OR (\"description\" = @p2 AND \"active\" = @p3))");
        result.Parameters.Should().HaveCount(4);
        result.Parameters[0].Should().Be(18);
        result.Parameters[1].Should().Be("John%");
        result.Parameters[2].Should().Be("Seattle");
        result.Parameters[3].Should().Be(true);
    }

    [Fact]
    public void Translate_DeeplyNestedExpression_ThrowsArgumentException()
    {
        // Build a chain deeper than MaxExpressionDepth
        FilterExpression expression = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.Equal,
            new Literal("root", LiteralType.Text));

        for (var i = 0; i < PostgresSqlFilterTranslator.MaxExpressionDepth + 1; i++)
        {
            expression = new BinaryExpression(
                expression,
                BinaryOperator.And,
                new BinaryExpression(
                    new PropertyReference("age"),
                    BinaryOperator.GreaterThan,
                    new Literal(i, LiteralType.Number)));
        }

        var act = () => _translator.Translate(expression, _resource);

        act.Should().Throw<ArgumentException>()
            .WithMessage($"*maximum nesting depth of {PostgresSqlFilterTranslator.MaxExpressionDepth}*");
    }

    [Fact]
    public void Translate_ExpressionAtMaxDepth_Succeeds()
    {
        // Build a chain that stays within the limit.
        // Each AND adds 3 nodes (AND itself + property + literal), so use fewer iterations.
        FilterExpression expression = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.Equal,
            new Literal("root", LiteralType.Text));

        // 10 nesting levels is well within the 50 limit
        for (var i = 0; i < 10; i++)
        {
            expression = new BinaryExpression(
                expression,
                BinaryOperator.And,
                new BinaryExpression(
                    new PropertyReference("age"),
                    BinaryOperator.GreaterThan,
                    new Literal(i, LiteralType.Number)));
        }

        var act = () => _translator.Translate(expression, _resource);

        act.Should().NotThrow();
    }

    private static void AssertGeographicLiteralClampedBeforeWebMercator(string sql, int targetSrid)
    {
        var targetLiteral = targetSrid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var transform = sql.IndexOf("ST_Transform(", StringComparison.Ordinal);
        var clip = sql.IndexOf("ST_ClipByBox2D(", StringComparison.Ordinal);
        var target = sql.IndexOf(", " + targetLiteral + ")", StringComparison.Ordinal);
        transform.Should().BeGreaterThanOrEqualTo(0);
        clip.Should().BeGreaterThan(transform);
        target.Should().BeGreaterThan(clip);
        sql.Should().Contain("ST_MakeEnvelope(-180, -85.0511287798066, 180, 85.0511287798066, 4326)");
        sql.Should().NotContain("ST_Transform(ST_GeomFromWKB(@p0, @p1), " + targetLiteral + ")");
    }

    private static MetadataV2Object CreateResource(MetadataV2SpatialReference? spatialReference = null)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "res-test-layer",
                Name = "TestLayer",
                Description = "Test layer for SQL translation",
            },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = spatialReference ?? MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "geom",
            },
            SchemaFields =
            [
                Field("id", MetadataV2FieldType.Integer, nullable: false, semanticRoles: ["id.primary"]),
                Field("geom", MetadataV2FieldType.Geometry, nullable: false, semanticRoles: ["geometry.primary"]),
                Field("name", MetadataV2FieldType.String),
                Field("age", MetadataV2FieldType.Integer),
                Field("active", MetadataV2FieldType.Boolean),
                Field("description", MetadataV2FieldType.String),
                Field("field", MetadataV2FieldType.String),
                Field("status", MetadataV2FieldType.String),
                Field("timestamp", MetadataV2FieldType.DateTime),
                Field("event_time", MetadataV2FieldType.Time),
                Field("tags", MetadataV2FieldType.Json),
            ],
        };

    private static MetadataV2Field Field(
        string name,
        MetadataV2FieldType type,
        bool nullable = true,
        params string[] semanticRoles)
        => new()
        {
            Name = name,
            Type = type,
            Nullable = nullable,
            SemanticRoles = semanticRoles,
        };

    // GSR SQL parity: clauses are parsed by the GeoServices SQL parser and
    // must translate to parameterized PostgreSQL — only allowlisted constructs ever
    // reach the database, and every literal becomes a bound parameter.

    [Fact]
    public void Translate_GeoServicesExtractYear_EmitsExtractAndParameterizesLiteral()
    {
        var expression = new GeoServicesSqlParser().Parse("EXTRACT(YEAR FROM timestamp) = 2024");

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be("EXTRACT(YEAR FROM \"timestamp\") = @p0");
        result.Parameters.Should().ContainSingle().Which.Should().Be(2024L);
    }

    [Fact]
    public void Translate_GeoServicesCastAs_EmitsTypeCastWithoutParameterizingType()
    {
        var expression = new GeoServicesSqlParser().Parse("CAST(age AS TEXT) = '42'");

        var result = _translator.Translate(expression, _resource);

        // The type token is interpolated from the allowlist (not bound), but the
        // compared value remains a bound parameter.
        result.Sql.Should().Be("(\"age\")::TEXT = @p0");
        result.Parameters.Should().ContainSingle().Which.Should().Be("42");
    }

    [Fact]
    public void Translate_GeoServicesCastVarcharWithLength_EmitsLengthBoundedCast()
    {
        var expression = new GeoServicesSqlParser().Parse("CAST(age AS VARCHAR(20)) = '42'");

        var result = _translator.Translate(expression, _resource);

        // The length is preserved so the cast truncates exactly as GSR does;
        // only the compared value is parameterized.
        result.Sql.Should().Be("(\"age\")::VARCHAR(20) = @p0");
        result.Parameters.Should().ContainSingle().Which.Should().Be("42");
    }

    [Fact]
    public void Translate_GeoServicesCastDecimalWithPrecisionScale_EmitsNumericWithArguments()
    {
        var expression = new GeoServicesSqlParser().Parse("CAST(age AS DECIMAL(10, 2)) > 1");

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be("(\"age\")::NUMERIC(10,2) > @p0");
        result.Parameters.Should().ContainSingle().Which.Should().Be((long)1);
    }

    [Fact]
    public void Translate_GeoServicesStringConcatenation_EmitsConcatWithBoundLiterals()
    {
        var expression = new GeoServicesSqlParser().Parse("name || ' ' || description = 'a b'");

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be("CONCAT(CAST(\"name\" AS text), CAST(@p0 AS text), CAST(\"description\" AS text)) = @p1");
        result.Parameters.Should().HaveCount(2);
        result.Parameters[0].Should().Be(" ");
        result.Parameters[1].Should().Be("a b");
    }

    // ------------------------------------------------------------------
    // LIKE ESCAPE, extended EXTRACT fields, CASE.
    // Every test asserts the literal payloads remain bound parameters so the
    // SQL-injection boundary is preserved.
    // ------------------------------------------------------------------

    [Fact]
    public void Translate_GeoServicesLikeEscape_EmitsEscapeClauseWithBoundParameters()
    {
        var expression = new GeoServicesSqlParser().Parse("name LIKE '%50!%%' ESCAPE '!'");

        var result = _translator.Translate(expression, _resource);

        // Both the pattern and the escape character are bound; only the column and
        // the LIKE/ESCAPE keywords are interpolated.
        result.Sql.Should().Be("\"name\" LIKE @p0 ESCAPE @p1");
        result.Parameters.Should().HaveCount(2);
        result.Parameters[0].Should().Be("%50!%%");
        result.Parameters[1].Should().Be("!");
    }

    [Fact]
    public void Translate_GeoServicesNotLikeEscape_EmitsNotLikeEscapeClause()
    {
        var expression = new GeoServicesSqlParser().Parse("name NOT LIKE 'a!_b' ESCAPE '!'");

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be("\"name\" NOT LIKE @p0 ESCAPE @p1");
        result.Parameters.Should().HaveCount(2);
        result.Parameters[0].Should().Be("a!_b");
        result.Parameters[1].Should().Be("!");
    }

    [Theory]
    [InlineData("DOW", "DOW")]
    [InlineData("DOY", "DOY")]
    [InlineData("QUARTER", "QUARTER")]
    [InlineData("WEEK", "WEEK")]
    [InlineData("EPOCH", "EPOCH")]
    public void Translate_GeoServicesExtendedExtractField_EmitsExtractWithBoundComparand(string field, string sqlField)
    {
        var expression = new GeoServicesSqlParser().Parse($"EXTRACT({field} FROM timestamp) >= 1");

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be($"EXTRACT({sqlField} FROM \"timestamp\") >= @p0");
        result.Parameters.Should().ContainSingle().Which.Should().Be(1L);
    }

    [Fact]
    public void Translate_GeoServicesSearchedCase_EmitsCaseExpressionWithBoundResults()
    {
        var expression = new GeoServicesSqlParser().Parse(
            "CASE WHEN age >= 18 THEN 'adult' ELSE 'minor' END = 'adult'");

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be("(CASE WHEN \"age\" >= @p0 THEN @p1 ELSE @p2 END) = @p3");
        result.Parameters.Should().HaveCount(4);
        result.Parameters[0].Should().Be(18L);
        result.Parameters[1].Should().Be("adult");
        result.Parameters[2].Should().Be("minor");
        result.Parameters[3].Should().Be("adult");
    }

    [Fact]
    public void Translate_GeoServicesSearchedCaseWithoutElse_OmitsElseBranch()
    {
        var expression = new GeoServicesSqlParser().Parse(
            "CASE WHEN active = TRUE THEN 1 END > 0");

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be("(CASE WHEN \"active\" = @p0 THEN @p1 END) > @p2");
        result.Parameters.Should().HaveCount(3);
        result.Parameters[0].Should().Be(true);
        result.Parameters[1].Should().Be(1L);
        result.Parameters[2].Should().Be(0L);
    }

    [Fact]
    public void Translate_GeoServicesSimpleCase_DesugarsSelectorEqualityWithBoundValues()
    {
        var expression = new GeoServicesSqlParser().Parse(
            "CASE status WHEN 'A' THEN 1 WHEN 'B' THEN 2 ELSE 0 END = 1");

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be(
            "(CASE WHEN \"status\" = @p0 THEN @p1 WHEN \"status\" = @p2 THEN @p3 ELSE @p4 END) = @p5");
        result.Parameters.Should().HaveCount(6);
        result.Parameters[0].Should().Be("A");
        result.Parameters[2].Should().Be("B");
    }

    // ---- Injection-safety proofs ----

    [Fact]
    public void Translate_LikeEscapeWithInjectionPayload_BindsPayloadNotInterpolated()
    {
        var expression = new GeoServicesSqlParser().Parse(
            "name LIKE ''' OR 1=1 --' ESCAPE '!'");

        var result = _translator.Translate(expression, _resource);

        // The tautology payload never appears in the SQL string — it is a bound parameter.
        result.Sql.Should().Be("\"name\" LIKE @p0 ESCAPE @p1");
        result.Sql.Should().NotContain("OR 1=1");
        result.Parameters[0].Should().Be("' OR 1=1 --");
    }

    [Fact]
    public void Translate_CaseWithInjectionPayload_BindsAllBranchLiterals()
    {
        var expression = new GeoServicesSqlParser().Parse(
            "CASE WHEN name = ''' OR 1=1 --' THEN 'x'' ; DROP TABLE features --' ELSE 'safe' END = 'safe'");

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be("(CASE WHEN \"name\" = @p0 THEN @p1 ELSE @p2 END) = @p3");
        result.Sql.Should().NotContain("DROP TABLE");
        result.Sql.Should().NotContain("OR 1=1");
        result.Parameters[0].Should().Be("' OR 1=1 --");
        result.Parameters[1].Should().Be("x' ; DROP TABLE features --");
    }

    [Fact]
    public void Translate_ArrayContainedByOnJsonField_WithJsonAttributes_ParenthesizesAttributePath()
    {
        var jsonTranslator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var array = new ArrayLiteral([
            new Literal("a", LiteralType.Text),
            new Literal("b", LiteralType.Text),
        ]);
        var predicate = new ArrayPredicate(
            ArrayOperator.ContainedBy,
            new PropertyReference("tags"),
            array);

        var result = jsonTranslator.Translate(predicate, _resource);

        result.Sql.Should().Be("@p0::jsonb @> (\"attributes\" -> 'tags')");
    }

    [Fact]
    public void Translate_ArrayContainsLiteralOnJsonField_WithJsonAttributes_ParenthesizesAttributePath()
    {
        var jsonTranslator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var array = new ArrayLiteral([
            new Literal("a", LiteralType.Text),
            new Literal("b", LiteralType.Text),
        ]);
        var predicate = new ArrayPredicate(
            ArrayOperator.Contains,
            array,
            new PropertyReference("tags"));

        var result = jsonTranslator.Translate(predicate, _resource);

        result.Sql.Should().Be("@p0::jsonb @> (\"attributes\" -> 'tags')");
    }

    [Fact]
    public void Translate_TimePropertyFilter_GuardsOmittedSecondsSegment()
    {
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);

        var result = translator.Translate(
            new BinaryExpression(
                new PropertyReference("event_time"),
                BinaryOperator.Equal,
                new Literal(new TimeOnly(12, 30), LiteralType.Text)),
            _resource);

        result.Sql.Should().Contain("COALESCE(NULLIF(split_part(");
        result.Sql.Should().NotContain("':', 3)::numeric");
    }

    [Theory]
    [InlineData(MetadataV2FieldType.Float)]
    [InlineData(MetadataV2FieldType.Double)]
    public void Translate_ModuloOperator_OnFloatAndDoubleJsonFields_CastsOperandsToNumeric(
        MetadataV2FieldType fieldType)
    {
        var resource = CreateResource() with
        {
            SchemaFields = [.. CreateResource().SchemaFields, Field("height", fieldType)],
        };
        var expression = new BinaryExpression(
            new BinaryExpression(
                new PropertyReference("height"),
                BinaryOperator.Modulo,
                new Literal(2, LiteralType.Number)),
            BinaryOperator.Equal,
            new Literal(0, LiteralType.Number));

        var result = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(expression, resource);

        result.Sql.Should().Contain("MOD(");
        result.Sql.Should().Contain("::numeric");
        result.Sql.Should().NotContain(" % ");
    }

    [Theory]
    [InlineData(SpatialOperator.DWithin)]
    [InlineData(SpatialOperator.Beyond)]
    public void Translate_FesDistanceInMeters_OnSirgas2000LayerWithoutIsGeographicFlag_UsesGeographyMeters(
        SpatialOperator spatialOperator)
    {
        var resource = CreateResource(new MetadataV2SpatialReference
        {
            Srid = 4674,
            Crs = "EPSG:4674",
            IsGeographic = false,
        });
        var wkb = new byte[] { 1, 2, 3, 4 };
        var geometry = new GeometryLiteral(wkb, 4674, "POINT(-47.9 -15.8)");
        var spatial = new SpatialDistancePredicate(
            spatialOperator,
            new PropertyReference("geom"),
            geometry,
            new Literal(1000d, LiteralType.Number))
        {
            DistanceInMeters = true,
        };

        var result = _translator.Translate(spatial, resource);

        result.Sql.Should().Contain("ST_Transform(\"geom\"::geometry, 4326)::geography");
        result.Sql.Should().NotContain("spatial_ref_sys");
        result.Parameters.Should().Contain(1000d);
    }
}

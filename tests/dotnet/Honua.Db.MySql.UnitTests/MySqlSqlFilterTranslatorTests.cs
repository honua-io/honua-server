// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Db.MySql;
using Honua.Db.MySql.Queries.Filters;

namespace Honua.Db.MySql.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public class MySqlSqlFilterTranslatorTests
{
    private readonly MySqlSqlFilterTranslator _translator = new();
    private readonly MetadataV2Object _resource;

    public MySqlSqlFilterTranslatorTests()
    {
        _resource = CreateResource("parcels", MetadataV2GeometryType.Polygon);
    }

    [Fact]
    public void Translate_PropertyEqualsLiteral_BackticksFieldAndParameterizesValue()
    {
        var filter = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.Equal,
            new Literal("Acme", LiteralType.Text));

        var result = _translator.Translate(filter, _resource);

        Assert.Equal("`name` = @p0", result.Sql);
        Assert.Single(result.Parameters);
        Assert.Equal("Acme", result.Parameters[0]);
    }

    [Theory]
    [InlineData(BinaryOperator.NotEqual, "<>")]
    [InlineData(BinaryOperator.LessThan, "<")]
    [InlineData(BinaryOperator.LessThanOrEqual, "<=")]
    [InlineData(BinaryOperator.GreaterThan, ">")]
    [InlineData(BinaryOperator.GreaterThanOrEqual, ">=")]
    [InlineData(BinaryOperator.Like, "LIKE")]
    [InlineData(BinaryOperator.NotLike, "NOT LIKE")]
    public void Translate_BinaryOperators_RenderExpectedSqlOperator(BinaryOperator op, string expectedToken)
    {
        var filter = new BinaryExpression(
            new PropertyReference("area"),
            op,
            new Literal(10.0, LiteralType.Number));

        var result = _translator.Translate(filter, _resource);

        Assert.Contains(expectedToken, result.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CASEI")]
    [InlineData("LOWER")]
    public void Translate_CaseFoldingFunction_RendersLowerOnBothOperands(string function)
    {
        var filter = new BinaryExpression(
            new FunctionCall(function, [new PropertyReference("name")]),
            BinaryOperator.Equal,
            new FunctionCall(function, [new Literal("ACME", LiteralType.Text)]));

        var result = _translator.Translate(filter, _resource);

        Assert.Equal("LOWER(`name`) = LOWER(@p0)", result.Sql);
        Assert.Equal("ACME", result.Parameters[0]);
    }

    [Fact]
    public void Translate_AndExpression_WrapsBothSides()
    {
        var filter = new BinaryExpression(
            new BinaryExpression(
                new PropertyReference("area"),
                BinaryOperator.GreaterThan,
                new Literal(10.0, LiteralType.Number)),
            BinaryOperator.And,
            new BinaryExpression(
                new PropertyReference("name"),
                BinaryOperator.Equal,
                new Literal("Acme", LiteralType.Text)));

        var result = _translator.Translate(filter, _resource);

        Assert.Equal("(`area` > @p0 AND `name` = @p1)", result.Sql);
        Assert.Equal(2, result.Parameters.Count);
    }

    [Fact]
    public void Translate_IsNullUnary_GeneratesIsNullClause()
    {
        var filter = new UnaryExpression(UnaryOperator.IsNull, new PropertyReference("name"));

        var result = _translator.Translate(filter, _resource);

        Assert.Equal("`name` IS NULL", result.Sql);
    }

    [Fact]
    public void Translate_IsNullUnaryForUnknownField_ThrowsTypedException()
    {
        var filter = new UnaryExpression(
            UnaryOperator.IsNull,
            new PropertyReference("collection_specific_field"));

        var exception = Assert.Throws<UnknownFilterFieldException>(
            () => _translator.Translate(filter, _resource));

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
            () => _translator.Translate(filter, _resource));

        Assert.Equal("collection_specific_field", exception.PropertyName);
    }

    [Fact]
    public void Translate_IntersectsSpatialPredicate_UsesMbrAndStIntersects()
    {
        var filter = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01, 0x02], 4326, "POINT"));

        var result = _translator.Translate(filter, _resource);

        // Default flavor is Mysql, so the axis-order=long-lat option is emitted on
        // ST_GeomFromWKB to interpret canonical X/Y WKB on geographic SRSes.
        Assert.Equal(
            "(MBRIntersects(`geometry`, ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat')) AND ST_Intersects(`geometry`, ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat')))",
            result.Sql);
        Assert.Single(result.Parameters);
    }

    [Theory]
    [InlineData(SpatialOperator.Contains, "ST_Contains")]
    [InlineData(SpatialOperator.Within, "ST_Within")]
    [InlineData(SpatialOperator.Crosses, "ST_Crosses")]
    [InlineData(SpatialOperator.Touches, "ST_Touches")]
    [InlineData(SpatialOperator.Overlaps, "ST_Overlaps")]
    [InlineData(SpatialOperator.Disjoint, "ST_Disjoint")]
    [InlineData(SpatialOperator.Equals, "ST_Equals")]
    public void Translate_SpatialPredicate_MapsToExpectedFunction(SpatialOperator op, string expectedFunction)
    {
        var filter = new SpatialPredicate(
            op,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01], 4326, "POINT"));

        var result = _translator.Translate(filter, _resource);

        Assert.StartsWith(expectedFunction, result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Translate_DWithinDistance_OnPointLayer_UsesStDistanceOnWgs84Ellipsoid()
    {
        // MySQL ST_Distance on EPSG:4326 is the host geodetic distance. The sphere is not
        // within 0.05% of the WGS 84 spheroid for a 1° longitude span at 60°N.
        var pointResource = CreateResource("stations", MetadataV2GeometryType.Point);

        var filter = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01], 4326, "POINT"),
            new Literal(100.0, LiteralType.Number));

        var result = _translator.Translate(filter, pointResource);

        Assert.Contains("ST_Distance(", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Distance_Sphere", result.Sql, StringComparison.Ordinal);
        Assert.Contains("<= @p1", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Translate_DWithinDistance_MariaDbPointLayer_KeepsSphereFallbackVisible()
    {
        // MariaDB has no spheroid distance. The mean-radius sphere stays in the SQL.
        var translator = new MySqlSqlFilterTranslator(MySqlEngineFlavor.MariaDb);
        var pointResource = CreateResource("stations", MetadataV2GeometryType.Point);
        var filter = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01], 4326, "POINT"),
            new Literal(100.0, LiteralType.Number));

        var result = translator.Translate(filter, pointResource);

        Assert.Contains("ST_Distance_Sphere(", result.Sql, StringComparison.Ordinal);
        Assert.Contains("6371008.8", result.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MetadataV2GeometryType.Polygon)]
    [InlineData(MetadataV2GeometryType.MultiPolygon)]
    [InlineData(MetadataV2GeometryType.LineString)]
    [InlineData(MetadataV2GeometryType.MultiLineString)]
    public void Translate_SpatialDistance_OnNonPointLayer_ThrowsNotSupported(MetadataV2GeometryType geometryType)
    {
        var nonPointResource = CreateResource("non_point", geometryType);

        var filter = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01], 4326, "POINT"),
            new Literal(100.0, LiteralType.Number));

        var ex = Assert.Throws<NotSupportedException>(() => _translator.Translate(filter, nonPointResource));
        Assert.Contains("point layers", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Translate_BeyondDistance_OnPolygonLayer_ThrowsNotSupported()
    {
        var filter = new SpatialDistancePredicate(
            SpatialOperator.Beyond,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01], 4326, "POINT"),
            new Literal(50.0, LiteralType.Number));

        var ex = Assert.Throws<NotSupportedException>(() => _translator.Translate(filter, _resource));
        Assert.Contains("point layers", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Translate_DWithinDistance_OnMultiPointLayer_UsesStDistanceOnWgs84Ellipsoid()
    {
        var multiPointResource = CreateResource("swarm", MetadataV2GeometryType.MultiPoint);

        var filter = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01], 4326, "POINT"),
            new Literal(100.0, LiteralType.Number));

        var result = _translator.Translate(filter, multiPointResource);

        Assert.Contains("ST_Distance(", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Distance_Sphere", result.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(3857)]
    [InlineData(2154)]
    [InlineData(4269)]
    public void Translate_SpatialDistance_NonGeographicLayerSrid_ThrowsNotSupported(int layerSrid)
    {
        // ST_Distance_Sphere is documented for EPSG:4326 / SRID 0 only. Mirror the
        // FeatureQuery.SpatialFilter SRID guard so OGC API Features / OData distance
        // predicates against non-WGS84 layers fail with the same descriptive contract
        // instead of leaking ER_INVALID_GIS_DATA from the engine.
        var resource = CreateResource("stations", MetadataV2GeometryType.Point, layerSrid);

        var filter = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01], layerSrid, "POINT"),
            new Literal(100.0, LiteralType.Number));

        var ex = Assert.Throws<NotSupportedException>(() => _translator.Translate(filter, resource));
        Assert.Contains("EPSG:4326 or SRID 0", ex.Message, StringComparison.Ordinal);
        Assert.Contains(layerSrid.ToString(CultureInfo.InvariantCulture), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Translate_DWithinDistance_Srid0PointLayer_UsesStDistanceSphere()
    {
        // SRID 0 (Cartesian, no SRS) is the second SRID MySQL ST_Distance_Sphere
        // documents as accepted. Mirror the MySqlFeatureQueryBuilder coverage so the
        // CQL2 path is consistent.
        var srid0Resource = CreateResource("stations_no_srs", MetadataV2GeometryType.Point, srid: 0);

        var filter = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01], 0, "POINT"),
            new Literal(100.0, LiteralType.Number));

        var result = _translator.Translate(filter, srid0Resource);

        Assert.Contains("ST_Distance_Sphere", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Translate_GeometryLiteralCrossSrid_ThrowsNotSupported()
    {
        var filter = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01], 3857, "POINT"));

        var ex = Assert.Throws<NotSupportedException>(() => _translator.Translate(filter, _resource));
        Assert.Contains("Cross-SRID", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Translate_UnsupportedExpression_ThrowsNotSupported()
    {
        var filter = new ArrayPredicate(
            ArrayOperator.Contains,
            new PropertyReference("name"),
            new ArrayLiteral([new Literal("x", LiteralType.Text)]));

        var ex = Assert.Throws<NotSupportedException>(() => _translator.Translate(filter, _resource));
        Assert.Contains("ArrayPredicate", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Translate_PropertyReferenceUnknownField_ThrowsTypedException()
    {
        var filter = new BinaryExpression(
            new PropertyReference("ghost_field"),
            BinaryOperator.Equal,
            new Literal("x", LiteralType.Text));

        var exception = Assert.Throws<UnknownFilterFieldException>(
            () => _translator.Translate(filter, _resource));

        Assert.Equal("ghost_field", exception.PropertyName);
    }

    [Fact]
    public void Translate_InEmptyValueList_ReturnsFalse()
    {
        var filter = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.In,
            new ValueList([]));

        var result = _translator.Translate(filter, _resource);

        Assert.Equal("FALSE", result.Sql);
    }

    [Fact]
    public void Translate_NotInEmptyValueList_ReturnsTrue()
    {
        var filter = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.NotIn,
            new ValueList([]));

        var result = _translator.Translate(filter, _resource);

        Assert.Equal("TRUE", result.Sql);
    }

    [Theory]
    [InlineData("geom")]
    [InlineData("shape")]
    [InlineData("geometry")]
    [InlineData("GEOM")]
    public void Translate_GeometryAliasIsNotNull_ResolvesToConfiguredGeometryColumn(string alias)
    {
        // When a CQL2 / OGC filter references a geometry alias (geom/shape/geometry) outside
        // a spatial predicate — e.g. `geom IS NOT NULL` — the translator must resolve the
        // alias to the layer's configured geometry column. Quoting the alias text directly
        // would emit SQL against a non-existent column whenever the backing geometry column
        // has a non-default name. Mirrors the alias handling in spatial-expression paths so
        // attribute and spatial filters agree.
        var resource = CreateResource(
            "non_default_geom",
            MetadataV2GeometryType.Polygon,
            geometryFieldName: "the_geom",
            fields:
            [
                Field("id", MetadataV2FieldType.BigInteger, nullable: false, semanticRoles: ["id.primary"]),
                Field("the_geom", MetadataV2FieldType.Geometry, nullable: false, semanticRoles: ["geometry.primary"]),
            ]);

        var filter = new UnaryExpression(UnaryOperator.IsNotNull, new PropertyReference(alias));

        var result = _translator.Translate(filter, resource);

        Assert.Equal("`the_geom` IS NOT NULL", result.Sql);
    }

    [Fact]
    public void Translate_GeometryAliasShadowedByAttribute_PrefersAttributeColumn()
    {
        // If a layer happens to expose an attribute literally named "geom" (and the geometry
        // column is something else), filters referencing "geom" target the attribute, not the
        // geometry. Field-by-name lookup wins over alias resolution to avoid silently
        // redirecting user filters away from the column they explicitly named.
        var resource = CreateResource(
            "geom_attribute",
            MetadataV2GeometryType.Polygon,
            geometryFieldName: "the_geom",
            fields:
            [
                Field("id", MetadataV2FieldType.BigInteger, nullable: false, semanticRoles: ["id.primary"]),
                Field("geom", MetadataV2FieldType.String),
                Field("the_geom", MetadataV2FieldType.Geometry, nullable: false, semanticRoles: ["geometry.primary"]),
            ]);

        var filter = new BinaryExpression(
            new PropertyReference("geom"),
            BinaryOperator.Equal,
            new Literal("x", LiteralType.Text));

        var result = _translator.Translate(filter, resource);

        Assert.Equal("`geom` = @p0", result.Sql);
    }

    [Fact]
    public void Translate_MariaDbFlavor_OmitsAxisOrderOption()
    {
        // CQL2 / OGC translator emits ST_GeomFromWKB for geometry literals; on MariaDB the
        // 3-arg axis-order form is unsupported and would error at evaluation time. The
        // flavor parameter must be honored so MariaDB users can run filters that include
        // geometry literals (STAC bbox, OGC API Features bbox, etc.).
        var translator = new MySqlSqlFilterTranslator(MySqlEngineFlavor.MariaDb);
        var filter = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01, 0x02], 4326, "POINT"));

        var result = translator.Translate(filter, _resource);

        Assert.Contains("ST_GeomFromWKB(@p0, 4326)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("axis-order", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Translate_NestedComparisonPredicate_ParenthesizesInnerComparison()
    {
        var inner = new BinaryExpression(new PropertyReference("area"), BinaryOperator.GreaterThan, new Literal(1.0, LiteralType.Number));
        var flag = new Literal(true, LiteralType.Boolean);

        Assert.Equal("(`area` > @p0) = @p1", _translator.Translate(new BinaryExpression(inner, BinaryOperator.Equal, flag), _resource).Sql);
        Assert.Equal("@p0 = (`area` > @p1)", _translator.Translate(new BinaryExpression(flag, BinaryOperator.Equal, inner), _resource).Sql);
        Assert.Equal("(`area` IS NULL) IS NULL", _translator.Translate(new UnaryExpression(UnaryOperator.IsNull, new UnaryExpression(UnaryOperator.IsNull, new PropertyReference("area"))), _resource).Sql);
        Assert.Equal("(`area` > @p0) IS NOT NULL", _translator.Translate(new UnaryExpression(UnaryOperator.IsNotNull, inner), _resource).Sql);
    }

    [Theory]
    [InlineData(2.8125)]
    [InlineData(180.0)]
    public void Translate_WideAndWorldGeographicEnvelope_SplitsWkbAndUsesPlanarIntersects(double maxX)
    {
        var filter = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geometry"),
            new GeometryLiteral(CreateEnvelopeWkb(BoundingBox.Create(-180.0, -90.0, maxX, 90.0)), 4326, "BBOX"));

        var result = _translator.Translate(filter, _resource);

        Assert.Equal(
            "(MBRIntersects(`geometry`, ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat')) AND ST_Intersects(ST_SRID(`geometry`, 0), ST_SRID(ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'), 0)))",
            result.Sql);
        var wkb = Assert.IsType<byte[]>(Assert.Single(result.Parameters));
        Assert.Equal(6u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(5, 4)));
    }

    [Theory]
    [InlineData(SpatialOperator.Contains)]
    [InlineData(SpatialOperator.Within)]
    [InlineData(SpatialOperator.Crosses)]
    [InlineData(SpatialOperator.Touches)]
    [InlineData(SpatialOperator.Overlaps)]
    [InlineData(SpatialOperator.Disjoint)]
    [InlineData(SpatialOperator.Equals)]
    public void Translate_WideGeographicEnvelopeExactRelations_BindTheUndividedBoxOnPlanarCoordinates(SpatialOperator spatialOperator)
    {
        var worldWkb = CreateEnvelopeWkb(BoundingBox.Create(-180.0, -90.0, 180.0, 90.0));
        var filter = new SpatialPredicate(
            spatialOperator,
            new PropertyReference("geometry"),
            new GeometryLiteral(worldWkb, 4326, "BBOX"));

        var result = _translator.Translate(filter, _resource);

        Assert.Equal(
            $"ST_{spatialOperator}(ST_SRID(`geometry`, 0), ST_SRID(ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'), 0))",
            result.Sql);
        Assert.Equal(worldWkb, Assert.IsType<byte[]>(Assert.Single(result.Parameters)));
    }

    [Theory]
    [InlineData(SpatialOperator.Contains)]
    [InlineData(SpatialOperator.Intersects)]
    public void Translate_AntimeridianCrossingBox_BindsBothHalvesUnchanged(SpatialOperator spatialOperator)
    {
        var halves = EnvelopeWkb.MultiPolygon(BoundingBox.Create(170, -20, 180, 20), BoundingBox.Create(-180, -20, -170, 20));
        var filter = new SpatialPredicate(spatialOperator, new GeometryLiteral(halves, 4326, "BBOX"), new PropertyReference("geometry"));

        var result = _translator.Translate(filter, _resource);

        Assert.Equal(halves, Assert.IsType<byte[]>(Assert.Single(result.Parameters)));
    }

    [Fact]
    public void Translate_SubHemisphereGeographicEnvelope_UsesPlanarComparisonWithoutSplitting()
    {
        var boxWkb = CreateEnvelopeWkb(BoundingBox.Create(-125.0, 25.0, -65.0, 50.0));
        var filter = new SpatialPredicate(
            SpatialOperator.Contains,
            new GeometryLiteral(boxWkb, 4326, "BBOX"),
            new PropertyReference("geometry"));

        var result = _translator.Translate(filter, _resource);

        Assert.Equal(
            "ST_Contains(ST_SRID(ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'), 0), ST_SRID(`geometry`, 0))",
            result.Sql);
        Assert.Equal(boxWkb, Assert.IsType<byte[]>(Assert.Single(result.Parameters)));
    }

    [Fact]
    public void Translate_WideEnvelopeOnMariaDbAndProjectedSrid_KeepsNativeWkbAndPredicate()
    {
        var worldWkb = CreateEnvelopeWkb(BoundingBox.Create(-180.0, -90.0, 180.0, 90.0));
        var mariaDbResult = new MySqlSqlFilterTranslator(MySqlEngineFlavor.MariaDb).Translate(
            new SpatialPredicate(SpatialOperator.Intersects, new PropertyReference("geometry"), new GeometryLiteral(worldWkb, 4326, "BBOX")),
            _resource);

        Assert.DoesNotContain("ST_SRID(", mariaDbResult.Sql, StringComparison.Ordinal);
        Assert.Equal(worldWkb, Assert.IsType<byte[]>(Assert.Single(mariaDbResult.Parameters)));

        var projected = CreateResource("parcels_3857", MetadataV2GeometryType.Polygon, srid: 3857);
        var projectedResult = _translator.Translate(
            new SpatialPredicate(SpatialOperator.Intersects, new PropertyReference("geometry"), new GeometryLiteral(worldWkb, 3857, "BBOX")),
            projected);

        Assert.DoesNotContain("ST_SRID(", projectedResult.Sql, StringComparison.Ordinal);
        Assert.Equal(worldWkb, Assert.IsType<byte[]>(Assert.Single(projectedResult.Parameters)));
    }

    [Theory]
    [InlineData(MySqlEngineFlavor.MariaDb, 4326)]
    [InlineData(MySqlEngineFlavor.Mysql, 0)]
    public void Translate_SpatialDistance_NonPointLiteralOnSpherePath_ThrowsNotSupported(MySqlEngineFlavor flavor, int srid)
    {
        var translator = new MySqlSqlFilterTranslator(flavor);
        var pointResource = CreateResource("stations", MetadataV2GeometryType.Point, srid: srid);
        var filter = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geometry"),
            new GeometryLiteral(CreateEnvelopeWkb(BoundingBox.Create(0, 0, 1, 1)), srid, "POLYGON"),
            new Literal(100.0, LiteralType.Number));

        Assert.Throws<NotSupportedException>(() => translator.Translate(filter, pointResource));
    }

    private static byte[] CreateEnvelopeWkb(BoundingBox box)
    {
        var wkb = new byte[1 + 4 + 4 + 4 + (5 * 2 * sizeof(double))];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1), 3u);
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(5), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(9), 5u);
        ReadOnlySpan<double> coords = [box.MinX, box.MinY, box.MaxX, box.MinY, box.MaxX, box.MaxY, box.MinX, box.MaxY, box.MinX, box.MinY];
        for (var i = 0; i < coords.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(13 + (i * sizeof(double))), coords[i]);
        }

        return wkb;
    }

    private static MetadataV2Object CreateResource(
        string name,
        MetadataV2GeometryType geometryType,
        int srid = 4326,
        string geometryFieldName = "geometry",
        IReadOnlyList<MetadataV2Field>? fields = null)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"res-{name}", Name = name },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = new MetadataV2SpatialReference
                {
                    Srid = srid,
                    Crs = $"EPSG:{srid}",
                    IsGeographic = srid is 4326 or 0,
                },
                GeometryType = geometryType,
                PrimaryGeometryField = geometryFieldName,
            },
            SchemaFields = fields ??
            [
                Field("id", MetadataV2FieldType.BigInteger, nullable: false, semanticRoles: ["id.primary"]),
                Field("name", MetadataV2FieldType.String),
                Field("area", MetadataV2FieldType.Double),
                Field(geometryFieldName, MetadataV2FieldType.Geometry, nullable: false, semanticRoles: ["geometry.primary"]),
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
}

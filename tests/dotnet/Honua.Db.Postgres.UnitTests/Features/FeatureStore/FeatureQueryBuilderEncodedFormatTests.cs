// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.ObjectPool;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureQueryBuilderEncodedFormatTests
{
    [Fact]
    public void BuildSelectGeoJsonQuery_UsesPostGisEncoder()
    {
        var queryBuilder = CreateQueryBuilder();

        var result = queryBuilder.BuildSelectGeoJsonQuery(layerId: 1, query: new FeatureQuery());

        result.Sql.Should().Contain("ST_AsGeoJSON(");
        result.Sql.Should().Contain("ST_AsGeoJSON(").And.Contain(", 8, 0)");
        result.Sql.Should().Contain("AS geometry");
        result.Sql.Should().NotContain("ST_AsBinary(");
    }

    [Fact]
    public void BuildSelectRawGeoJsonQuery_WithPublicIdAttribute_ProjectsIdAndStrippedAttributes()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            PublicIdAttributeName = "id"
        };

        var result = queryBuilder.BuildSelectRawGeoJsonQuery(layerId: 1, query: query);

        result.Sql.Should().Contain("attributes -> $2 AS public_id");
        result.Sql.Should().Contain("(attributes - $2)::text AS attributes");
        result.Sql.Should().Contain("ST_AsGeoJSON(");
        result.WhereParameters.Should().Equal("id");
    }

    [Fact]
    public void BuildSelectGeoServicesPointQuery_WithPublicIdAttribute_ProjectsIdAndStrippedAttributes()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            PublicIdAttributeName = "id"
        };

        var result = queryBuilder.BuildSelectGeoServicesPointQuery(layerId: 1, query: query);

        result.Sql.Should().Contain("attributes -> $2 AS public_id");
        result.Sql.Should().Contain("(attributes - $2)::text AS attributes");
        result.Sql.Should().Contain("CASE WHEN GeometryType(geometry) = 'POINT' THEN ST_X(geometry) ELSE NULL END AS x");
        result.Sql.Should().Contain("CASE WHEN GeometryType(geometry) = 'POINT' THEN ST_Y(geometry) ELSE NULL END AS y");
        result.WhereParameters.Should().Equal("id");
    }

    [Fact]
    public void BuildSelectKmlQuery_UsesPostGisEncoder()
    {
        var queryBuilder = CreateQueryBuilder();

        var result = queryBuilder.BuildSelectKmlQuery(layerId: 1, query: new FeatureQuery());

        result.Sql.Should().Contain("ST_AsKML(");
        result.Sql.Should().Contain("AS geometry");
        result.Sql.Should().NotContain("ST_AsBinary(");
    }

    [Fact]
    public void GetGeometryGeoJsonExpression_NormalizesRingWinding()
    {
        var processor = new GeometryProcessor(geoJsonTextPrecision: 8);

        var expression = processor.GetGeometryGeoJsonExpression(
            Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType.Geometry,
            new FeatureQuery());

        // RFC 7946 §3.1.6 right-hand-rule enforcement.
        expression.Should().Contain("ST_AsGeoJSON(ST_Reverse(ST_ForcePolygonCW(ST_Reverse(");
    }

    [Fact]
    public void BuildGmlQueries_AttributeOnlyProjection_OmitsGeometryEncoding()
    {
        var builder = CreateQueryBuilder();
        var query = new FeatureQuery { ExcludeGeometry = true, OutputSrid = 3857 };

        var regular = builder.BuildSelectGmlQuery(1, query);
        var paged = builder.BuildOptimizedSelectGmlQuery(1, query);
        foreach (var sql in new[] { regular.Sql, paged.Sql })
        {
            sql.Should().Contain("NULL::text AS geometry");
            sql.Should().NotContain("ST_AsGML").And.NotContain("ST_Transform");
        }
    }

    [Fact]
    public void GetGeometryGmlExpression_NormalizesRingWinding()
    {
        var processor = new GeometryProcessor(geoJsonTextPrecision: 8);

        var expression = processor.GetGeometryGmlExpression(
            Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType.Geometry,
            new FeatureQuery());

        // GML 3.2 / ISO 19107 surface patches require right-hand-rule winding.
        expression.Should().Contain("ST_AsGML(3, ST_Reverse(ST_ForcePolygonCW(ST_Reverse(");
    }

    [Fact]
    public void GetGeometryKmlExpression_NormalizesRingWinding()
    {
        var processor = new GeometryProcessor(geoJsonTextPrecision: 8);

        var expression = processor.GetGeometryKmlExpression(
            Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType.Geometry,
            new FeatureQuery());

        // KML polygons use right-hand-rule winding, and GeometryCollection members are dumped into MultiGeometry.
        expression.Should().Contain("FROM (VALUES (ST_Reverse(ST_ForcePolygonCW(ST_Reverse(");
        expression.Should().Contain("GeometryType(kml_geom.g) = 'GEOMETRYCOLLECTION'");
        expression.Should().Contain("'<MultiGeometry>' || string_agg(ST_AsKML(kml_part.geom,");
        expression.Should().Contain("FROM ST_Dump(kml_geom.g) AS kml_part WHERE NOT ST_IsEmpty(kml_part.geom)");
        expression.Should().Contain("ELSE ST_AsKML(kml_geom.g,");
    }

    [Fact]
    public void BuildSelectGeobufQuery_UsesPostGisEncoder()
    {
        var queryBuilder = CreateQueryBuilder();
        var resource = CreateResource();

        var result = queryBuilder.BuildSelectGeobufQuery(resource, layerId: 1, query: new FeatureQuery());

        result.Sql.Should().Contain("SELECT ST_AsGeobuf(q, 'geometry') FROM (");
        result.Sql.Should().Contain("AS geometry");
        result.Sql.Should().NotContain("ST_AsBinary(");
        result.Sql.Should().NotContain("attributes::text AS attributes");
        result.Sql.Should().Contain("attributes->> $2 AS \"name\"");
        result.Sql.Should().Contain("NULLIF(attributes->> $3, '')::integer AS \"population\"");
        result.Sql.Should().Contain("NULLIF(attributes->> $4, '')::boolean AS \"active\"");
        result.WhereParameters.Should().Equal("name", "population", "active");
    }

    [Fact]
    public void BuildSelectGeobufQuery_WithKnnFilter_AppliesNearestNeighborOrderingAndLimit()
    {
        var queryBuilder = CreateQueryBuilder();
        var resource = CreateResource();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.CreateKnnFilter(new byte[] { 1, 2, 3 }, count: 5, srid: 4326)
        };

        var result = queryBuilder.BuildSelectGeobufQuery(resource, layerId: 1, query: query);

        result.Sql.Should().Contain("ORDER BY ST_Distance(");
        result.Sql.Should().Contain("::geography");
        result.Sql.Should().Contain(" LIMIT $");
    }

    [Fact]
    public void BuildSelectGeobufQuery_TemporalAndJsonFields_UsesEpochAwareCastsWithoutDuplicateParams()
    {
        var queryBuilder = CreateQueryBuilder();
        var resource = CreateResource() with
        {
            SchemaFields =
            [
                Field("objectid", MetadataV2FieldType.Integer, nullable: false, semanticRoles: ["id.primary"]),
                Field("shape", MetadataV2FieldType.Geometry, nullable: true, semanticRoles: ["geometry.primary"]),
                Field("observed_at", MetadataV2FieldType.DateTime),
                Field("recorded_on", MetadataV2FieldType.Date),
                Field("extra", MetadataV2FieldType.Json),
            ]
        };

        var result = queryBuilder.BuildSelectGeobufQuery(resource, layerId: 1, query: new FeatureQuery());

        result.Sql.Should().Contain("to_timestamp(NULLIF(attributes->> $2, '')::double precision / 1000.0)");
        result.Sql.Should().Contain(")::date AS \"recorded_on\"");
        result.Sql.Should().Contain("attributes -> $4 AS \"extra\"");
        result.WhereParameters.Should().Equal("observed_at", "recorded_on", "extra");
    }

    private static FeatureQueryBuilder CreateQueryBuilder()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor(geoJsonTextPrecision: 8);
        return new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);
    }

    private static MetadataV2Object CreateResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-test-layer", Name = "Test Layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "shape",
            },
            SchemaFields =
            [
                Field("objectid", MetadataV2FieldType.Integer, nullable: false, semanticRoles: ["id.primary"]),
                Field("shape", MetadataV2FieldType.Geometry, nullable: true, semanticRoles: ["geometry.primary"]),
                Field("name", MetadataV2FieldType.String),
                Field("population", MetadataV2FieldType.Integer),
                Field("active", MetadataV2FieldType.Boolean),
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

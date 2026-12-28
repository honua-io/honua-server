// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Queries.Filters;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.ObjectPool;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed class PostgresRc3ParitySqlTests
{
    [UnitTest]
    public void Translate_OrdinaryColumnsNamedShapeAndObjectId_UseAttributesNotSystemColumns()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "fid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, SemanticRoles = ["geometry.primary"] },
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "object_id", Type = MetadataV2FieldType.String }
            ]
        };
        var parsed = new GeoServicesSqlParser().Parse("shape = 'circle' AND object_id = 'EXT-9'");
        var normalized = FilterExpressionNormalizer.Normalize(parsed, resource);

        var sql = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(normalized, resource);

        sql.Sql.Should().Contain("\"attributes\" ->> 'shape'");
        sql.Sql.Should().Contain("\"attributes\" ->> 'object_id'");
        sql.Sql.Should().NotContain("::geometry");
        sql.Sql.Should().NotContain("\"objectid\"");
    }

    [UnitTest]
    public void Translate_PhysicalBigIntObjectIdAlongsideCustomPrimaryId_UsesPhysicalColumn()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger },
                new MetadataV2Field { Name = "public_id", Type = MetadataV2FieldType.String, SemanticRoles = ["id.primary"] }
            ]
        };
        var parsed = new GeoServicesSqlParser().Parse("objectid > 900");
        var normalized = FilterExpressionNormalizer.Normalize(parsed, resource);

        var sql = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(normalized, resource);

        sql.Sql.Should().Contain("\"objectid\" >");
        sql.Sql.Should().NotContain("\"attributes\" ->> 'objectid'");
    }

    [UnitTest]
    public void Translate_IntervalRangeCharLengthTimeNationalStringAndDecimal_EmitsParameterizedSql()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "open_time", Type = MetadataV2FieldType.Time },
                new MetadataV2Field { Name = "created_at", Type = MetadataV2FieldType.DateTime },
                new MetadataV2Field { Name = "amount", Type = MetadataV2FieldType.Decimal }
            ]
        };
        var parsed = new GeoServicesSqlParser().Parse(
            "CHAR_LENGTH(name) = 5 AND name = N'Tokyo' AND open_time >= time '09:30:00' "
            + "AND created_at >= TIMESTAMP '2025-01-01 00:00:00' + INTERVAL '1 02:03:04' DAY TO SECOND "
            + "AND amount = 12.34");
        var normalized = FilterExpressionNormalizer.Normalize(parsed, resource);

        var sql = new PostgresSqlFilterTranslator(useJsonAttributes: false).Translate(normalized, resource);

        sql.Sql.Should().Contain("CHAR_LENGTH(");
        sql.Sql.Should().Contain("CAST(@p");
        sql.Sql.Should().Contain("AS interval day to second)");
        sql.Parameters.Should().Contain("Tokyo");
        sql.Parameters.Should().Contain(new TimeOnly(9, 30, 0));
        sql.Parameters.Should().Contain("1 02:03:04");
        sql.Parameters.Should().Contain(12.34m);
    }

    [UnitTheory]
    [InlineData(5070, 4326)]
    [InlineData(3413, 4326)]
    [InlineData(3031, 4326)]
    [InlineData(5070, 3857)]
    public void BuildFilterTransformExpression_ProjectedEnvelope_DensifiesAndHandlesPoles(int fromSrid, int toSrid)
    {
        var sql = DatumTransformSql.BuildFilterTransformExpression(
            "g",
            new DatumTransformSql.FilterTransform(fromSrid, toSrid, Selection: null)
            {
                IsEnvelope = true,
                Relationship = SpatialRelationship.Intersects
            });

        sql.Should().Contain("ST_Segmentize(");
        sql.Should().Contain("CASE WHEN stats.any_cross AND abs(stats.winding) >= 180.0 THEN ST_Covers(");
        sql.Should().Contain("ST_ClipByBox2D(");
    }

    [UnitTest]
    public void BuildSelectQuery_RelationFilter_UsesStRelateWithIndexProbeOnlyWhenIntersecting()
    {
        var builder = new FeatureQueryBuilder(new DefaultObjectPoolProvider().CreateStringBuilderPool(), new GeometryProcessor());
        var intersecting = builder.BuildSelectQuery(1, new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [1, 2, 3],
                Srid = 4326,
                SpatialRelationship = SpatialRelationship.Relation,
                RelationPattern = "T********"
            }
        });
        var disjoint = builder.BuildSelectQuery(1, new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [1, 2, 3],
                Srid = 4326,
                SpatialRelationship = SpatialRelationship.Relation,
                RelationPattern = "FF*FF****"
            }
        });

        intersecting.Sql.Should().Contain(" && ").And.Contain("ST_Relate(");
        intersecting.WhereParameters.Should().Contain("T********");
        disjoint.Sql.Should().NotContain(" && ").And.Contain("ST_Relate(");
        disjoint.WhereParameters.Should().Contain("FF*FF****");
    }

    [UnitTheory]
    [InlineData(SpatialRelationship.Contains, "ST_Contains(")]
    [InlineData(SpatialRelationship.Within, "ST_Within(")]
    [InlineData(SpatialRelationship.Disjoint, "ST_Disjoint(")]
    [InlineData(SpatialRelationship.Crosses, "ST_Crosses(")]
    [InlineData(SpatialRelationship.Touches, "ST_Touches(")]
    [InlineData(SpatialRelationship.Overlaps, "ST_Overlaps(")]
    [InlineData(SpatialRelationship.Equals, "ST_Equals(")]
    public void BuildSelectQuery_BufferedNonIntersectsRelationship_BuffersGeometryBeforePredicate(
        SpatialRelationship relationship,
        string expectedPredicate)
    {
        var builder = new FeatureQueryBuilder(new DefaultObjectPoolProvider().CreateStringBuilderPool(), new GeometryProcessor());
        var built = builder.BuildSelectQuery(1, new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [1, 2, 3],
                Srid = 4326,
                SpatialRelationship = relationship,
                Distance = 250,
                DistanceUnit = DistanceUnit.Meters
            }
        });

        built.Sql.Should().Contain("ST_Buffer(").And.Contain(expectedPredicate);
        built.WhereParameters.Should().Contain(250d);
    }

    [UnitTest]
    public void FeatureProviderCapabilities_ReadWritePostgis_AdvertisesSupportsTopFeatures()
    {
        FeatureProviderCapabilities.ReadWritePostgis.SupportsTopFeatures.Should().BeTrue();
        FeatureProviderCapabilities.ReadOnlyMySql.SupportsTopFeatures.Should().BeFalse();
    }
}

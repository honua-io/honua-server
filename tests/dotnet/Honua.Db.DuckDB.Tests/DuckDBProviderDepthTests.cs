// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.DuckDB.Features.FeatureStore.Services;
using Honua.Db.DuckDB.Features.Infrastructure;
using Honua.Db.DuckDB.Queries.Filters;
using Honua.TestKit.Attributes;

namespace Honua.Db.DuckDB.Tests;

[Trait("Tier", "Fast")]
public sealed class DuckDBProviderDepthTests
{
    private const int TestLayerId = 0;

    [UnitTest]
    public void BuildH3AggregationQuery_EwkbPolyfillWithEmbeddedSrid_StripsSridFlag()
    {
        var ewkb = BuildEwkbPoint(4326, 1.0, 2.0);
        var h3 = new H3AggregationQuery
        {
            Resolution = 5,
            PolyfillGeometry = ewkb,
            PolyfillSrid = 4326,
        };

        var result = CreateBuilder().BuildH3AggregationQuery(TestLayerId, new FeatureQuery(), h3);

        var bound = Assert.IsType<byte[]>(result.WhereParameters[1]);
        AssertPlainWkbWithoutSridFlag(bound);
    }

    [UnitTest]
    public void BuildSelectQuery_EwkbSpatialFilterWithEmbeddedSrid_StripsSridFlag()
    {
        var ewkb = BuildEwkbPoint(4326, 1.0, 2.0);
        var query = new FeatureQuery
        {
            SpatialFilter = new SpatialFilter
            {
                Geometry = ewkb,
                Srid = 4326,
                SpatialRelationship = SpatialRelationship.Intersects,
            },
        };

        var result = CreateBuilder().BuildSelectQuery(TestLayerId, query);

        var bound = Assert.IsType<byte[]>(result.WhereParameters[0]);
        AssertPlainWkbWithoutSridFlag(bound);
    }

    [UnitTest]
    public void SqlFilterTranslator_EwkbGeometryLiteralWithEmbeddedSrid_StripsSridFlag()
    {
        var ewkb = BuildEwkbPoint(4326, 1.0, 2.0);
        var filter = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            new GeometryLiteral(ewkb, 4326, "POINT"));
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true },
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "geom",
            },
            SchemaFields = [new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry }],
        };

        var result = new DuckDbSqlFilterTranslator().Translate(filter, resource);

        var bound = Assert.IsType<byte[]>(result.Parameters[0]);
        AssertPlainWkbWithoutSridFlag(bound);
    }

    private static DuckDBFeatureQueryBuilder CreateBuilder()
    {
        var mapping = new DuckDBLayerMapping
        {
            LayerId = TestLayerId,
            TableName = "parcels",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
        };
        return new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([mapping]));
    }

    private static byte[] BuildEwkbPoint(int srid, double x, double y)
    {
        var buffer = new byte[1 + 4 + 4 + 16];
        buffer[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1, 4), 0x20000001u);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(5, 4), srid);
        BinaryPrimitives.WriteDoubleLittleEndian(buffer.AsSpan(9, 8), x);
        BinaryPrimitives.WriteDoubleLittleEndian(buffer.AsSpan(17, 8), y);
        return buffer;
    }

    private static void AssertPlainWkbWithoutSridFlag(byte[] wkb)
    {
        var type = BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4));
        Assert.Equal(0u, type & 0x20000000u);
        Assert.Equal(21, wkb.Length);
    }
}

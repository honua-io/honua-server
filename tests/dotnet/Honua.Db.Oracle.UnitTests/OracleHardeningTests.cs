// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Oracle.Features.FeatureStore.Services;

namespace Honua.Db.Oracle.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class OracleHardeningTests
{
    private static readonly IReadOnlyList<string> _attributeColumns = ["NAME", "AREA"];

    private static OracleLayerMapping BuildMapping(int? srid = 4326)
        => OracleLayerMapping.FromStorage(7, new LayerStorageMapping(
            TableName: "PARCELS",
            SchemaName: "GIS",
            CatalogName: null,
            DatabaseName: null,
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: srid));

    private static byte[] CreatePointWkb(double x, double y)
    {
        var wkb = new byte[21];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1), 1u);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(5), x);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(13), y);
        return wkb;
    }

    [Fact]
    public void BuildSelectQuery_SpatialFilterWithZeroSrid_InheritsLayerSrid()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = new SpatialFilter
            {
                Geometry = CreatePointWkb(-157.85, 21.31),
                Srid = 0,
                SpatialRelationship = SpatialRelationship.Intersects,
            },
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(srid: 4326), query, _attributeColumns);

        Assert.Contains("SDO_GEOMETRY(a.geom.SDO_GTYPE, 4326,", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_NegativeLimitAndOffset_ClampsBothToZero()
    {
        var query = new FeatureQuery { Limit = -5, Offset = -3 };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("OFFSET :p0 ROWS FETCH NEXT :p1 ROWS ONLY", result.Sql, StringComparison.Ordinal);
        Assert.Equal(0, result.WhereParameters[0]);
        Assert.Equal(0, result.WhereParameters[1]);
    }

    [Fact]
    public void BuildObjectIdsQuery_NegativeLimit_ClampsLimitToZero()
    {
        var query = new FeatureQuery { Limit = -2 };

        var result = OracleFeatureQueryBuilder.BuildObjectIdsQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("FETCH NEXT :p1 ROWS ONLY", result.Sql, StringComparison.Ordinal);
        Assert.Equal(0, result.WhereParameters[0]);
        Assert.Equal(0, result.WhereParameters[1]);
    }
}

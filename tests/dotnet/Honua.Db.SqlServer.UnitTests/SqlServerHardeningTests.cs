// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.SqlServer.Features.FeatureStore.Services;

namespace Honua.Db.SqlServer.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SqlServerHardeningTests
{
    private static readonly IReadOnlyList<string> _attributeColumns = ["name", "area"];

    private static SqlServerLayerMapping BuildMapping()
        => SqlServerLayerMapping.FromStorage(7, new LayerStorageMapping(
            TableName: "parcels",
            SchemaName: "dbo",
            CatalogName: null,
            DatabaseName: null,
            PrimaryKeyColumn: "objectid",
            GeometryColumn: "shape",
            StorageSrid: 4326));

    [Fact]
    public void BuildSelectQuery_NegativeOffsetWithLimit_ClampsOffsetToZero()
    {
        var query = new FeatureQuery { Limit = 10, Offset = -5 };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("OFFSET @p0 ROWS FETCH NEXT @p1 ROWS ONLY", result.Sql, StringComparison.Ordinal);
        Assert.Equal(0, result.WhereParameters[0]);
        Assert.Equal(10, result.WhereParameters[1]);
    }

    [Fact]
    public void BuildObjectIdsQuery_NegativeOffsetWithLimit_ClampsOffsetToZero()
    {
        var query = new FeatureQuery { Limit = 10, Offset = -5 };

        var result = SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("OFFSET @p0 ROWS FETCH NEXT @p1 ROWS ONLY", result.Sql, StringComparison.Ordinal);
        Assert.Equal(0, result.WhereParameters[0]);
        Assert.Equal(10, result.WhereParameters[1]);
    }
}

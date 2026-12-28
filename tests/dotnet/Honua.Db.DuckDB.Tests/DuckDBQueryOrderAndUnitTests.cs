// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.DuckDB.Features.FeatureStore.Services;
using Honua.Db.DuckDB.Features.Infrastructure;

namespace Honua.Db.DuckDB.Tests;

public sealed class DuckDBQueryOrderAndUnitTests
{
    private const int TestLayerId = 1;

    private static DuckDBFeatureQueryBuilder CreateBuilder(int srid = 4326)
        => new(new DuckDBLayerRegistry([
            new DuckDBLayerMapping
            {
                LayerId = TestLayerId,
                TableName = "parcels",
                GeometryColumn = "geom",
                ObjectIdColumn = "id",
                Srid = srid,
                AttributeColumns = ["name", "area"]
            }
        ]));

    [Fact]
    public void BuildSelectQuery_WithOrderByAndLimit_AppendsObjectIdTiebreaker()
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc("name")),
            Limit = 10,
            Offset = 20
        };

        var result = CreateBuilder().BuildSelectQuery(TestLayerId, query);

        Assert.Contains("ORDER BY \"name\" ASC, \"id\" ASC", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_WithOrderByIncludingObjectIdAndLimit_DoesNotDuplicateTiebreaker()
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc("name"), OrderByClause.Desc("id")),
            Limit = 10
        };

        var result = CreateBuilder().BuildSelectQuery(TestLayerId, query);

        Assert.Contains("ORDER BY \"name\" ASC, \"id\" DESC LIMIT", result.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(3089, 100d / (1200d / 3937d))]
    [InlineData(3465, 100d)]
    public void BuildSelectQuery_DistanceFilterOnProjectedSrid_UsesEpsgCatalogUnit(int srid, double expectedDistance)
    {
        var filter = SpatialFilter.CreateDistanceFilter(new byte[] { 1, 2, 3, 4 }, 100d, DistanceUnit.Meters, srid: srid);

        var result = CreateBuilder(srid).BuildSelectQuery(TestLayerId, new FeatureQuery { SpatialFilter = filter });

        Assert.Contains("ST_DWithin(", result.Sql, StringComparison.Ordinal);
        Assert.Equal(expectedDistance, Assert.IsType<double>(result.WhereParameters[^1]), precision: 9);
    }

    [Fact]
    public void BuildSelectQuery_DistanceFilterOnUnknownProjectedSrid_ThrowsNotSupported()
    {
        var filter = SpatialFilter.CreateDistanceFilter(new byte[] { 1, 2, 3, 4 }, 100d, DistanceUnit.Meters, srid: 999999);

        Assert.Throws<NotSupportedException>(
            () => CreateBuilder(999999).BuildSelectQuery(TestLayerId, new FeatureQuery { SpatialFilter = filter }));
    }
}

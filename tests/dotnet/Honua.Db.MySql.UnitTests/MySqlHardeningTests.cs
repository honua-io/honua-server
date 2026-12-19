// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.MySql.Features.FeatureStore.Services;
using Honua.Db.MySql.Features.Infrastructure;

namespace Honua.Db.MySql.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public class MySqlHardeningTests
{
    private const int LayerId = 1;

    private static MySqlFeatureQueryBuilder CreateBuilder()
    {
        var mapping = new MySqlLayerMapping
        {
            LayerId = LayerId,
            TableName = "parcels",
            SchemaName = "honua",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name", "area", "type"],
            GeometryType = GeometryType.Polygon,
        };
        return new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([mapping]));
    }

    [Fact]
    public void BuildSelectQuery_UndeclaredOrderByField_ThrowsArgumentException()
    {
        var query = new FeatureQuery { OrderBy = ImmutableArray.Create(OrderByClause.Asc("secret_col")) };

        Assert.Throws<ArgumentException>(() => CreateBuilder().BuildSelectQuery(LayerId, query));
    }

    [Fact]
    public void BuildSelectQuery_SparseNamedParametersInSqlFilter_MapsDenselyWithoutMisaligningSubsequentParams()
    {
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment("`name` = @p0 AND `type` = @p3", ["alpha", "beta"]) { Dialect = "mysql" },
            ObjectIds = ImmutableArray.Create(42L),
            Limit = 5,
        };

        var result = CreateBuilder().BuildSelectQuery(LayerId, query);

        Assert.Contains("(`name` = @p0 AND `type` = @p1)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("`id` IN (@p2)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT @p3", result.Sql, StringComparison.Ordinal);
        Assert.Equal(4, result.WhereParameters.Count);
        Assert.Equal("alpha", result.WhereParameters[0]);
        Assert.Equal("beta", result.WhereParameters[1]);
        Assert.Equal(42L, result.WhereParameters[2]);
        Assert.Equal(5, result.WhereParameters[3]);
    }

    [Fact]
    public void BuildSelectQuery_QuotedIdentifierContainingParameterMarker_IsNotRewritten()
    {
        var query = new FeatureQuery
        {
            TextSearch = new FeatureTextSearch(["name"], [new FeatureSearchTerm[] { new("dock", false) }]),
            SqlFilter = new SqlFragment("`col@p0` = @p0", ["ok"]) { Dialect = "mysql" },
        };

        var result = CreateBuilder().BuildSelectQuery(LayerId, query);

        Assert.Contains("`col@p0` = @p1", result.Sql, StringComparison.Ordinal);
        Assert.Equal("dock", result.WhereParameters[0]);
        Assert.Equal("ok", result.WhereParameters[1]);
    }

    [Fact]
    public void BuildSelectQuery_NegativeLimit_ClampsLimitToZero()
    {
        var query = new FeatureQuery { Limit = -5 };

        var result = CreateBuilder().BuildSelectQuery(LayerId, query);

        Assert.Contains("LIMIT @p0", result.Sql, StringComparison.Ordinal);
        Assert.Equal(0, result.WhereParameters[0]);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.MySql;
using Honua.Db.MySql.Features.FeatureStore.Services;
using Honua.Db.MySql.Features.Infrastructure;

namespace Honua.Db.MySql.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class MySqlWave18AuditTests
{
    private const int LayerId = 3;

    private static MySqlFeatureQueryBuilder CreateBuilder()
    {
        var mapping = new MySqlLayerMapping
        {
            LayerId = LayerId,
            TableName = "parcels",
            SchemaName = "gis",
            PrimaryKeyColumn = "id",
            GeometryColumn = "geom",
            Srid = 4326,
            GeometryType = GeometryType.Point,
            AttributeColumns = ["name"],
        };
        return new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([mapping]));
    }

    [Fact]
    public void BuildSelectQuery_SqlFilterSupplementsWhere_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            Where = "name = 'a'",
            SqlFilter = new SqlFragment("id > @p0", [5L]) { Dialect = "mysql" },
            SqlFilterSupplementsWhere = true,
        };

        Assert.Throws<NotSupportedException>(() =>
            CreateBuilder().BuildSelectQuery(LayerId, query));
    }

    [Fact]
    public void BuildSelectQuery_ObjectIdsExceedLimit_ThrowsNotSupported()
    {
        var ids = Enumerable.Range(1, 30_001).Select(i => (long)i).ToImmutableArray();
        var query = new FeatureQuery { ObjectIds = ids };

        Assert.Throws<NotSupportedException>(() =>
            CreateBuilder().BuildSelectQuery(LayerId, query));
    }
}

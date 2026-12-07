// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.ObjectPool;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureQueryBuilderZMTests
{
    private static FeatureQueryBuilder CreateQueryBuilder()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        return new FeatureQueryBuilder(stringBuilderPool, new GeometryProcessor());
    }

    [Fact]
    public void GeometrySelect_WithoutZorM_UsesPlainWkb()
    {
        var result = new GeometryProcessor().GetGeometrySelectExpression(
            Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType.Geometry,
            new FeatureQuery());

        result.Should().Contain("ST_AsBinary(");
        result.Should().NotContain("ST_AsEWKB(");
    }

    [Fact]
    public void BuildOptimizedSelectQuery_AttributeOnly_OmitsGeometryEncodingAndTransformation()
    {
        var query = new FeatureQuery { ExcludeGeometry = true, IncludeZ = true, OutputSrid = 3857 };
        var sql = CreateQueryBuilder().BuildOptimizedSelectQuery(1, query).Sql;

        sql.Should().Contain("NULL::bytea AS geometry");
        sql.Should().NotContain("ST_AsEWKB");
        sql.Should().NotContain("ST_Transform");

        var snapshot = CreateQueryBuilder().BuildOptimizedSelectQuery(1, query with { IncludeReadStateToken = true }).Sql;
        snapshot.Should().Contain("ST_AsEWKB");
    }

    [Fact]
    public void GeometrySelect_WithIncludeZ_UsesExtendedWkb()
    {
        var result = new GeometryProcessor().GetGeometrySelectExpression(
            Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType.Geometry,
            new FeatureQuery { IncludeZ = true });

        result.Should().Contain("ST_AsEWKB(");
        result.Should().NotContain("ST_AsBinary(");
    }

    [Fact]
    public void GeometrySelect_WithIncludeM_UsesExtendedWkb()
    {
        var result = new GeometryProcessor().GetGeometrySelectExpression(
            Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType.Geometry,
            new FeatureQuery { IncludeM = true });

        result.Should().Contain("ST_AsEWKB(");
    }

    [Fact]
    public void BuildOptimizedSelectQuery_WithIncludeZ_EmitsExtendedWkb()
    {
        var queryBuilder = CreateQueryBuilder();

        var result = queryBuilder.BuildOptimizedSelectQuery(
            layerId: 1,
            query: new FeatureQuery { IncludeZ = true });

        result.Sql.Should().Contain("ST_AsEWKB(");
    }

    [Fact]
    public void BuildOptimizedSelectQuery_Default_EmitsPlainWkb()
    {
        var queryBuilder = CreateQueryBuilder();

        var result = queryBuilder.BuildOptimizedSelectQuery(
            layerId: 1,
            query: new FeatureQuery());

        result.Sql.Should().Contain("ST_AsBinary(");
        result.Sql.Should().NotContain("ST_AsEWKB(");
    }

    [Fact]
    public void BuildTopFeaturesQuery_WithIncludeZ_EmitsExtendedWkb()
    {
        var queryBuilder = CreateQueryBuilder();

        var query = new FeatureQuery
        {
            IncludeZ = true,
            TopFilter = new TopFilter
            {
                TopCount = 1,
                GroupByFields = ImmutableArray.Create("category"),
                OrderByFields = ImmutableArray.Create(new OrderByClause("category", ascending: true)),
            },
        };

        var result = queryBuilder.BuildTopFeaturesQuery(layerId: 1, query);

        result.Sql.Should().Contain("ST_AsEWKB(");
    }
}

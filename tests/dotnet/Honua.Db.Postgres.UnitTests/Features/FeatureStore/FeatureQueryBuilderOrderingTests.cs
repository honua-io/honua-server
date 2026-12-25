// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.ObjectPool;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureQueryBuilderOrderingTests
{
    private static FeatureQueryBuilder CreateBuilder()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        return new FeatureQueryBuilder(stringBuilderPool, new GeometryProcessor());
    }

    [Theory]
    [InlineData(MetadataV2FieldType.Decimal, "::numeric")]
    [InlineData(MetadataV2FieldType.TimestampOffset, "::timestamptz")]
    public void BuildQuery_ExactAttributeOrdering_UsesDeclaredComparisonType(MetadataV2FieldType type, string cast)
    {
        var query = new FeatureQuery
        {
            OrderBy = [new OrderByClause("exact_value", ascending: true, type)]
        };
        var result = CreateBuilder().BuildSelectRawGeoJsonQuery(1, query);
        result.Sql.Should().Contain(cast);
        result.Sql.Should().NotContain("::double precision");
    }

    [Theory]
    [InlineData("created_at")]
    [InlineData("updated_at")]
    [InlineData("layer_id")]
    public void BuildQuery_OrderByNameSharedWithRowColumn_ReadsTheAttributeOnlyWhenSchemaBound(string field)
    {
        var rowColumnOrder = CreateBuilder().BuildSelectRawGeoJsonQuery(
            layerId: 1, new FeatureQuery { OrderBy = [new OrderByClause(field)] });
        var attributeOrder = CreateBuilder().BuildSelectRawGeoJsonQuery(
            layerId: 1, new FeatureQuery { OrderBy = [new OrderByClause(field, fieldType: MetadataV2FieldType.DateTime)] });

        rowColumnOrder.Sql.Should().Contain($"ORDER BY {field} ASC");
        attributeOrder.Sql.Should().NotContain($"ORDER BY {field} ASC");
        attributeOrder.WhereParameters.Should().Contain(field);
    }

    [Fact]
    public void BuildSelectQuery_AfterFeatureId_ContinuesInKeyOrder()
    {
        var result = CreateBuilder().BuildSelectQuery(layerId: 1, new FeatureQuery { AfterFeatureId = 41, Limit = 10 });

        result.Sql.Should().MatchRegex(@"AND objectid > \$\d+ ORDER BY objectid ASC");
        result.WhereParameters.Should().Contain(41L);
    }

    [Fact]
    public void BuildQuery_OrderByWithoutNullOrdering_EmitsNoNullsQualifier()
    {
        // Protocols that do not request explicit null placement (CQL2/WFS/GeoServices)
        // must keep the PostgreSQL defaults — no NULLS FIRST/LAST is emitted.
        var queryBuilder = CreateBuilder();
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(
                new OrderByClause("population", ascending: true, MetadataV2FieldType.Integer),
                new OrderByClause("name", ascending: false))
        };

        var result = queryBuilder.BuildSelectRawGeoJsonQuery(layerId: 1, query);

        result.Sql.Should().Contain("ORDER BY");
        result.Sql.Should().NotContain("NULLS");
    }

    [Fact]
    public void BuildQuery_OrderByWithNullsFirst_EmitsNullsFirstQualifier()
    {
        // OData v4 $orderby ascending requests NULLS FIRST (inverse of the PG default).
        var queryBuilder = CreateBuilder();
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(
                new OrderByClause("population", ascending: true, MetadataV2FieldType.Integer)
                {
                    NullOrdering = NullOrdering.NullsFirst
                })
        };

        var result = queryBuilder.BuildSelectRawGeoJsonQuery(layerId: 1, query);

        result.Sql.Should().Contain("ASC NULLS FIRST");
    }

    [Fact]
    public void BuildQuery_OrderByWithNullsLast_EmitsNullsLastQualifier()
    {
        // OData v4 $orderby descending requests NULLS LAST (inverse of the PG default).
        var queryBuilder = CreateBuilder();
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(
                new OrderByClause("population", ascending: false, MetadataV2FieldType.Integer)
                {
                    NullOrdering = NullOrdering.NullsLast
                })
        };

        var result = queryBuilder.BuildSelectRawGeoJsonQuery(layerId: 1, query);

        result.Sql.Should().Contain("DESC NULLS LAST");
    }

    [Fact]
    public void BuildQuery_MixedNullOrderingClauses_EmitsQualifierPerClause()
    {
        var queryBuilder = CreateBuilder();
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(
                new OrderByClause("population", ascending: true, MetadataV2FieldType.Integer)
                {
                    NullOrdering = NullOrdering.NullsFirst
                },
                new OrderByClause("name", ascending: false))
        };

        var result = queryBuilder.BuildSelectRawGeoJsonQuery(layerId: 1, query);

        result.Sql.Should().Contain("ASC NULLS FIRST");
        result.Sql.Should().Contain("DESC");
        result.Sql.Should().NotContain("DESC NULLS");
    }

    [Fact]
    public void BuildQuery_FirstPageLikeFilter_InjectsStableObjectIdOrder()
    {
        // A first page (Limit, no Offset, no OrderBy) with a LIKE filter must still receive a
        // stable tiebreaker ORDER BY objectid. Without it, page 1 returns an arbitrary
        // heap/plan order while page 2 (which carries an Offset and therefore injects
        // ORDER BY objectid) is drawn from a different ordering, silently skipping and
        // duplicating rows across the page boundary.
        var queryBuilder = CreateBuilder();
        var query = new FeatureQuery
        {
            Limit = 10,
            SqlFilter = new SqlFragment("attributes->>'name' LIKE @p0", new object?[] { "A%" })
        };

        var result = queryBuilder.BuildSelectRawGeoJsonQuery(layerId: 1, query);

        result.Sql.Should().Contain("ORDER BY objectid ASC");
    }
}

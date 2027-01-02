// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.ObjectPool;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureQueryBuilderStatisticsTests
{
    private const string FiniteExactValue =
        "CASE WHEN (attributes->>'exact_value')::numeric IN ('NaN', 'Infinity', '-Infinity') THEN NULL ELSE (attributes->>'exact_value')::numeric END";

    [Theory]
    [InlineData(StatisticType.Sum, "(SUM({0}))::double precision")]
    [InlineData(StatisticType.Max, "(MAX({0}))::double precision")]
    [InlineData(StatisticType.Count, "COUNT({0}) AS")]
    public void BuildStatisticsQuery_ExactDecimal_AggregatesFiniteNumericsBeforeConverting(StatisticType statisticType, string expected)
    {
        var sql = CreateQueryBuilder().BuildStatisticsQuery(1, ExactQuery(statisticType, MetadataV2FieldType.Decimal)).Sql;

        sql.Should().Contain(string.Format(CultureInfo.InvariantCulture, expected, FiniteExactValue));
    }

    [Fact]
    public void BuildStatisticsQuery_ExactTimestampOffset_OrdersAsTimestamp()
    {
        var sql = CreateQueryBuilder()
            .BuildStatisticsQuery(1, ExactQuery(StatisticType.Min, MetadataV2FieldType.TimestampOffset)).Sql;

        sql.Should().Contain("MIN(CASE WHEN");
        sql.Should().Contain("::timestamptz END)");
        sql.Should().NotContain("double precision)");
    }

    private static FeatureQuery ExactQuery(StatisticType statisticType, MetadataV2FieldType fieldType) => new()
    {
        OutStatistics = ImmutableArray.Create(new StatisticDefinition
        {
            StatisticType = statisticType,
            OnStatisticField = "exact_value",
            OutStatisticFieldName = "result",
            FieldType = fieldType
        })
    };

    [Fact]
    public void BuildStatisticsQuery_CastsNumericAndTemporalAggregatesToTypedExpressions()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Min,
                    OnStatisticField = "name",
                    OutStatisticFieldName = "min_name"
                },
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Max,
                    OnStatisticField = "created_at",
                    OutStatisticFieldName = "max_created_at",
                    FieldType = MetadataV2FieldType.DateTime
                },
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Sum,
                    OnStatisticField = "count",
                    OutStatisticFieldName = "sum_count"
                },
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Avg,
                    OnStatisticField = "ratio",
                    OutStatisticFieldName = "avg_ratio"
                })
        };

        var result = queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        result.Sql.Should().Contain("MIN(attributes->>'name') AS \"min_name\"");
        result.Sql.Should().Contain("MAX(CASE WHEN NULLIF((attributes->>'created_at')::text, '') ~ '^-?[0-9]+$'");
        result.Sql.Should().Contain("SUM((attributes->>'count')::numeric) AS \"sum_count\"");
        result.Sql.Should().Contain("AVG((attributes->>'ratio')::numeric) AS \"avg_ratio\"");
        result.Sql.Should().NotContain("MIN((attributes->>'name')::numeric)");
        result.Sql.Should().NotContain("MAX((attributes->>'created_at')::numeric)");
    }

    [Fact]
    public void BuildStatisticsQuery_WithNumericFieldTypeHint_CastsMinAndMaxToNumeric()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Min,
                    OnStatisticField = "bucket",
                    OutStatisticFieldName = "min_bucket",
                    FieldType = MetadataV2FieldType.Integer
                },
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Max,
                    OnStatisticField = "bucket",
                    OutStatisticFieldName = "max_bucket",
                    FieldType = MetadataV2FieldType.Integer
                })
        };

        var result = queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        result.Sql.Should().Contain("MIN((attributes->>'bucket')::numeric) AS \"min_bucket\"");
        result.Sql.Should().Contain("MAX((attributes->>'bucket')::numeric) AS \"max_bucket\"");
    }

    // An aggregate result set's columns are the statistic aliases and the group-by
    // fields, so ORDER BY must be able to name them. The emitted SQL is rebuilt from the
    // matched declaration (the aggregate expression / the group-by field expression), never
    // from the order-by clause's own text.
    [Fact]
    public void BuildStatisticsQuery_WithOrderByStatisticAlias_OrdersByTheAggregateExpression()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "objectid",
                    OutStatisticFieldName = "feature_count"
                }),
            GroupByFields = ImmutableArray.Create("category"),
            OrderBy = ImmutableArray.Create(new OrderByClause("feature_count", ascending: false))
        };

        var result = queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        result.Sql.Should().Contain("ORDER BY COUNT(objectid) DESC");
    }

    [Fact]
    public void BuildStatisticsQuery_WithLimit_EmitsLimitAfterOrderBy()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "objectid",
                OutStatisticFieldName = "feature_count"
            }),
            GroupByFields = ImmutableArray.Create("category"),
            Limit = 10001
        };

        var result = queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        result.Sql.Should().EndWith("ORDER BY attributes->>'category' ASC LIMIT $2");
        result.WhereParameters.Should().ContainSingle().Which.Should().Be(10001);
    }

    [Fact]
    public void BuildStatisticsQuery_WithLimitAndOffset_PreservesRequestedPage()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "objectid",
                OutStatisticFieldName = "feature_count"
            }),
            GroupByFields = ImmutableArray.Create("category"),
            Limit = 10001,
            Offset = 25
        };

        var result = queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        result.Sql.Should().EndWith("ORDER BY attributes->>'category' ASC LIMIT $2 OFFSET $3");
        result.WhereParameters.Should().Equal(10001, 25);
    }

    [Fact]
    public void BuildStatisticsQuery_WithMultipleGroupsAndLimitWithoutOrderBy_OrdersByAllGroupFields()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "objectid",
                OutStatisticFieldName = "feature_count"
            }),
            GroupByFields = ImmutableArray.Create("region", "category"),
            Limit = 100,
            Offset = 50
        };

        var result = queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        result.Sql.Should().EndWith("ORDER BY attributes->>'region' ASC, attributes->>'category' ASC LIMIT $2 OFFSET $3");
        result.WhereParameters.Should().Equal(100, 50);
    }

    [Fact]
    public void BuildStatisticsQuery_WithOrderByGroupByField_OrdersByTheGroupedExpression()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "objectid",
                    OutStatisticFieldName = "feature_count"
                }),
            GroupByFields = ImmutableArray.Create("category"),
            OrderBy = ImmutableArray.Create(new OrderByClause("category"))
        };

        var result = queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        result.Sql.Should().Contain("ORDER BY attributes->>'category' ASC");
    }

    [Fact]
    public void BuildStatisticsQuery_WithMultipleOrderByTerms_EmitsEachInOrder()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "objectid",
                    OutStatisticFieldName = "feature_count"
                }),
            GroupByFields = ImmutableArray.Create("category"),
            OrderBy = ImmutableArray.Create(
                new OrderByClause("feature_count", ascending: false),
                new OrderByClause("category"))
        };

        var result = queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        result.Sql.Should().Contain(
            "ORDER BY COUNT(objectid) DESC, attributes->>'category' ASC");
    }

    [Fact]
    public void BuildStatisticsQuery_WithoutOrderBy_EmitsNoOrderByClause()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "objectid",
                    OutStatisticFieldName = "feature_count"
                }),
            GroupByFields = ImmutableArray.Create("category")
        };

        var result = queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        result.Sql.Should().Contain("COUNT(objectid) AS \"feature_count\"");
        result.Sql.Should().Contain("GROUP BY attributes->>'category'");
        result.Sql.Should().NotContain("ORDER BY");
    }

    // The widened order-by surface stays bounded at the SQL boundary too: an order-by
    // field that matches no declared alias or group-by field is refused rather than
    // interpolated into the statement.
    [Fact]
    public void BuildStatisticsQuery_WithOrderByUndeclaredField_Throws()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "objectid",
                    OutStatisticFieldName = "feature_count"
                }),
            GroupByFields = ImmutableArray.Create("category"),
            OrderBy = ImmutableArray.Create(new OrderByClause("name"))
        };

        var act = () => queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void BuildStatisticsQuery_HavingBindsStringAndTimestampInsteadOfDouble()
    {
        var queryBuilder = CreateQueryBuilder();
        var created = new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Max,
                    OnStatisticField = "name",
                    OutStatisticFieldName = "max_name",
                    FieldType = MetadataV2FieldType.String
                },
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Max,
                    OnStatisticField = "created_at",
                    OutStatisticFieldName = "max_created_at",
                    FieldType = MetadataV2FieldType.DateTime
                }),
            GroupByFields = ImmutableArray.Create("kind"),
            Having = ImmutableArray.Create(
                new HavingCondition
                {
                    StatisticType = StatisticType.Max,
                    OnStatisticField = "name",
                    Operator = HavingComparisonOperator.GreaterThan,
                    FieldType = MetadataV2FieldType.String,
                    Value = 0,
                    TextValue = "beta"
                },
                new HavingCondition
                {
                    StatisticType = StatisticType.Max,
                    OnStatisticField = "created_at",
                    Operator = HavingComparisonOperator.GreaterThan,
                    FieldType = MetadataV2FieldType.DateTime,
                    Value = 0,
                    TimestampValue = created
                })
        };

        var result = queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        result.Sql.Should().Contain("MAX(attributes->>'name') > $2");
        result.Sql.Should().Contain("to_timestamp");
        result.Sql.Should().NotContain("::numeric) > $2");
        result.WhereParameters.Should().Equal("beta", created);
    }

    [Fact]
    public void BuildStatisticsQuery_WithOrderByInjectionAttempt_Throws()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "objectid",
                    OutStatisticFieldName = "feature_count"
                }),
            GroupByFields = ImmutableArray.Create("category"),
            OrderBy = ImmutableArray.Create(new OrderByClause("feature_count; DROP TABLE features--"))
        };

        var act = () => queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void BuildStatisticsQuery_WithOrderByAndOffsetAndGroupBy_AppendsMissingGroupByTieBreakers()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "objectid",
                    OutStatisticFieldName = "feature_count"
                }),
            GroupByFields = ImmutableArray.Create("category", "status"),
            OrderBy = ImmutableArray.Create(
                new OrderByClause("feature_count", ascending: false),
                new OrderByClause("status", ascending: false)),
            Limit = 25,
            Offset = 10
        };

        var result = queryBuilder.BuildStatisticsQuery(layerId: 1, query);

        result.Sql.Should().EndWith(
            "ORDER BY COUNT(objectid) DESC, attributes->>'status' DESC, attributes->>'category' ASC LIMIT $2 OFFSET $3");
    }

    [Fact]
    public void BuildStatisticsQuery_PagedOrderByStatisticWithNumericGroupKey_BreaksTiesByTheGroupedExpression()
    {
        var query = CountByPopulation(MetadataV2FieldType.Integer) with
        {
            OrderBy = ImmutableArray.Create(new OrderByClause("feature_count", ascending: false))
        };

        var sql = CreateQueryBuilder().BuildStatisticsQuery(1, query).Sql;

        var groupedExpression = sql.Split(" GROUP BY ")[1].Split(" ORDER BY ")[0];
        groupedExpression.Should().EndWith("::bigint");
        sql.Should().Contain($" ORDER BY COUNT(objectid) DESC, {groupedExpression} ASC");
    }

    [Theory]
    [InlineData(MetadataV2FieldType.Integer, "bigint")]
    [InlineData(MetadataV2FieldType.BigInteger, "bigint")]
    [InlineData(MetadataV2FieldType.Float, "double precision")]
    [InlineData(MetadataV2FieldType.Double, "double precision")]
    public void BuildStatisticsQuery_NumericGroupKeyWithoutOrderBy_SelectsGroupsAndOrdersByTheTypedKey(
        MetadataV2FieldType fieldType,
        string sqlType)
    {
        const string LenientNumeric =
            "(CASE WHEN btrim((attributes->>'population')::text) ~ '^[-+]?([0-9]+[.]?[0-9]*|[.][0-9]+)([eE][-+]?[0-9]+)?$' " +
            "THEN btrim((attributes->>'population')::text)::numeric END)";
        var typedKey = $"({LenientNumeric})::{sqlType}";

        var sql = CreateQueryBuilder().BuildStatisticsQuery(1, CountByPopulation(fieldType)).Sql;

        sql.Should().Contain($"SELECT {typedKey} AS ");
        sql.Should().Contain($" GROUP BY {typedKey} ORDER BY {typedKey} ASC");
    }

    [Fact]
    public void BuildStatisticsQuery_DecimalGroupKey_StaysTextToKeepDistinctValuesApart()
    {
        var sql = CreateQueryBuilder().BuildStatisticsQuery(1, CountByPopulation(MetadataV2FieldType.Decimal)).Sql;

        sql.Should().Contain(" GROUP BY attributes->>'population' ORDER BY attributes->>'population' ASC");
    }

    private static FeatureQuery CountByPopulation(MetadataV2FieldType fieldType) => new()
    {
        OutStatistics = ImmutableArray.Create(new StatisticDefinition
        {
            StatisticType = StatisticType.Count,
            OnStatisticField = "objectid",
            OutStatisticFieldName = "feature_count"
        }),
        GroupByFields = ImmutableArray.Create("population"),
        GroupByFieldTypes = ImmutableDictionary<string, MetadataV2FieldType>.Empty.Add("population", fieldType),
        Limit = 10
    };

    private static FeatureQueryBuilder CreateQueryBuilder()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        return new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);
    }
}

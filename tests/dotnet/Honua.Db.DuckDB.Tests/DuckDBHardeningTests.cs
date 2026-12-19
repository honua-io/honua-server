// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.DuckDB.Features.FeatureStore.Services;
using Honua.Db.DuckDB.Features.Infrastructure;

namespace Honua.Db.DuckDB.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public class DuckDBHardeningTests
{
    private const int TestLayerId = 0;

    private static DuckDBFeatureQueryBuilder CreateBuilder()
    {
        var mapping = new DuckDBLayerMapping
        {
            LayerId = TestLayerId,
            TableName = "parcels",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name", "area", "type", "created_date"],
        };
        return new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([mapping]));
    }

    [Fact]
    public void BuildSelectQuery_UndeclaredOrderByField_ThrowsArgumentException()
    {
        var query = new FeatureQuery { OrderBy = ImmutableArray.Create(OrderByClause.Asc("secret_col")) };

        Assert.Throws<ArgumentException>(() => CreateBuilder().BuildSelectQuery(TestLayerId, query));
    }

    [Fact]
    public void BuildTemporalExtentQuery_UndeclaredField_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(
            () => CreateBuilder().BuildTemporalExtentQuery(TestLayerId, "secret_col", TemporalPropertyType.DateTime));
    }

    [Fact]
    public void BuildStatisticsQuery_UndeclaredGroupByOrStatisticField_ThrowsArgumentException()
    {
        var builder = CreateBuilder();
        var badGroupBy = new FeatureQuery
        {
            GroupByFields = ImmutableArray.Create("secret_col"),
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "name",
                OutStatisticFieldName = "cnt",
            }),
        };
        var badStat = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Sum,
                OnStatisticField = "secret_col",
                OutStatisticFieldName = "total",
            }),
        };

        Assert.Throws<ArgumentException>(() => builder.BuildStatisticsQuery(TestLayerId, badGroupBy));
        Assert.Throws<ArgumentException>(() => builder.BuildStatisticsQuery(TestLayerId, badStat));
    }

    [Fact]
    public void BuildTopFeaturesQuery_UndeclaredFields_ThrowsArgumentException()
    {
        var builder = CreateBuilder();
        var badGroup = new FeatureQuery
        {
            TopFilter = new TopFilter
            {
                GroupByFields = ImmutableArray.Create("secret_col"),
                TopCount = 1,
                OrderByFields = ImmutableArray.Create(OrderByClause.Desc("area")),
            },
        };
        var badOrder = new FeatureQuery
        {
            TopFilter = new TopFilter
            {
                GroupByFields = ImmutableArray.Create("type"),
                TopCount = 1,
                OrderByFields = ImmutableArray.Create(OrderByClause.Desc("secret_col")),
            },
        };

        Assert.Throws<ArgumentException>(() => builder.BuildTopFeaturesQuery(TestLayerId, badGroup));
        Assert.Throws<ArgumentException>(() => builder.BuildTopFeaturesQuery(TestLayerId, badOrder));
    }

    [Fact]
    public void BuildDateBinsAndBinsQueries_UndeclaredField_ThrowsArgumentException()
    {
        var builder = CreateBuilder();
        var dateBin = new DateBinDefinition { BinField = "secret_col", CalendarUnit = "day" };
        var bin = new BinDefinition { Field = "secret_col", Type = BinType.FixedInterval, IntervalSize = 10 };

        Assert.Throws<ArgumentException>(() => builder.BuildDateBinsQuery(TestLayerId, new FeatureQuery(), dateBin));
        Assert.Throws<ArgumentException>(() => builder.BuildBinsQuery(TestLayerId, new FeatureQuery(), bin));
    }

    [Fact]
    public void BuildH3AggregationQuery_UndeclaredStatisticField_ThrowsArgumentException()
    {
        var h3 = new H3AggregationQuery
        {
            Resolution = 5,
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Sum,
                OnStatisticField = "secret_col",
                OutStatisticFieldName = "total",
            }),
        };

        Assert.Throws<ArgumentException>(() => CreateBuilder().BuildH3AggregationQuery(TestLayerId, new FeatureQuery(), h3));
    }
}

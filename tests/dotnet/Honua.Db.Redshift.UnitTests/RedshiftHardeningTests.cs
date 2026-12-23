// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Redshift.Features.FeatureStore.Services;

namespace Honua.Db.Redshift.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class RedshiftHardeningTests
{
    private static readonly string[] _attributes = ["name", "area"];

    private static RedshiftLayerMapping Mapping()
        => new()
        {
            LayerId = 1,
            TableName = "parcels",
            SchemaName = "honua",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            GeometryColumnType = RedshiftGeometryColumnType.Geometry,
        };

    [Fact]
    public void BuildQueries_NegativeLimit_ClampsLimitToZero()
    {
        var query = new FeatureQuery { Limit = -5 };

        var select = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);
        var ids = RedshiftFeatureQueryBuilder.BuildObjectIdsQuery(Mapping(), query, _attributes);
        var stats = RedshiftFeatureQueryBuilder.BuildStatistics(
            Mapping(),
            new FeatureQuery
            {
                Limit = -5,
                OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "id", OutStatisticFieldName = "cnt" }],
            },
            _attributes);

        Assert.Contains("LIMIT @p0", select.Sql, StringComparison.Ordinal);
        Assert.Equal(0, select.WhereParameters[0]);
        Assert.Contains("LIMIT @p0", ids.Sql, StringComparison.Ordinal);
        Assert.Equal(0, ids.WhereParameters[0]);
        Assert.Contains("LIMIT @p0", stats.Sql, StringComparison.Ordinal);
        Assert.Equal(0, stats.WhereParameters[0]);
    }

    [Fact]
    public void BuildStatistics_Avg_CastsColumnToDoublePrecision()
    {
        var stats = RedshiftFeatureQueryBuilder.BuildStatistics(
            Mapping(),
            new FeatureQuery
            {
                OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Avg, OnStatisticField = "area", OutStatisticFieldName = "avg_area" }],
                Having =
                [
                    new HavingCondition
                    {
                        StatisticType = StatisticType.Avg,
                        OnStatisticField = "area",
                        Operator = HavingComparisonOperator.GreaterThan,
                        Value = 1.5
                    }
                ]
            },
            _attributes);

        Assert.Contains("AVG(CAST(\"area\" AS DOUBLE PRECISION)) AS \"avg_area\"", stats.Sql, StringComparison.Ordinal);
        Assert.Contains("HAVING AVG(CAST(\"area\" AS DOUBLE PRECISION)) > @p0", stats.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStatistics_PagedGroupByWithoutOrderBy_OrdersByAllGroupByColumns()
    {
        var stats = RedshiftFeatureQueryBuilder.BuildStatistics(
            Mapping(),
            new FeatureQuery
            {
                OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "id", OutStatisticFieldName = "cnt" }],
                GroupByFields = ImmutableArray.Create("name", "area"),
                Limit = 10,
                Offset = 20
            },
            _attributes);

        Assert.Contains("ORDER BY \"name\", \"area\" LIMIT @p0 OFFSET @p1", stats.Sql, StringComparison.Ordinal);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.DuckDB.Features.FeatureStore.Services;
using Honua.Db.DuckDB.Features.Infrastructure;

namespace Honua.Db.DuckDB.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class DuckDBWave18AuditTests
{
    private const int TestLayerId = 1;

    private static DuckDBFeatureQueryBuilder CreateBuilder()
    {
        var mapping = new DuckDBLayerMapping
        {
            LayerId = TestLayerId,
            TableName = "parcels",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = 4326,
            AttributeColumns = ["val"],
        };
        return new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([mapping]));
    }

    [Fact]
    public void BuildSelectQuery_SqlFilterSupplementsWhere_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            Where = "val = 'a'",
            SqlFilter = new SqlFragment("id > $1", [10L]),
            SqlFilterSupplementsWhere = true,
        };

        Assert.Throws<NotSupportedException>(() =>
            CreateBuilder().BuildSelectQuery(TestLayerId, query));
    }

    [Fact]
    public void BuildSelectQuery_ObjectIdsExceedLimit_ThrowsNotSupported()
    {
        var ids = Enumerable.Range(1, 30_001).Select(i => (long)i).ToImmutableArray();
        var query = new FeatureQuery { ObjectIds = ids };

        Assert.Throws<NotSupportedException>(() =>
            CreateBuilder().BuildSelectQuery(TestLayerId, query));
    }

    [Theory]
    [InlineData(StatisticType.Stddev)]
    [InlineData(StatisticType.Var)]
    public void BuildH3AggregationQuery_KRingWithStddevOrVar_ThrowsNotSupported(StatisticType statType)
    {
        var h3Query = new H3AggregationQuery
        {
            Resolution = 5,
            KRingDistance = 1,
            OutStatistics =
            [
                new StatisticDefinition
                {
                    StatisticType = statType,
                    OnStatisticField = "val",
                    OutStatisticFieldName = "s_val",
                }
            ],
        };

        Assert.Throws<NotSupportedException>(() =>
            CreateBuilder().BuildH3AggregationQuery(TestLayerId, new FeatureQuery(), h3Query));
    }

    [Fact]
    public void BuildBinsQuery_FixedIntervalHugeRange_ThrowsArgumentOutOfRange()
    {
        var bin = new BinDefinition
        {
            Field = "val",
            Type = BinType.FixedInterval,
            IntervalStart = 0,
            IntervalEnd = 1e30,
            IntervalSize = 1,
        };

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CreateBuilder().BuildBinsQuery(TestLayerId, new FeatureQuery(), bin));
    }

    [Fact]
    public void BuildBinsQuery_FixedInterval_IncludesIsFinitePredicate()
    {
        var bin = new BinDefinition
        {
            Field = "val",
            Type = BinType.FixedInterval,
            IntervalStart = 0,
            IntervalEnd = 100,
            IntervalSize = 10,
        };

        var result = CreateBuilder().BuildBinsQuery(TestLayerId, new FeatureQuery(), bin);
        Assert.Contains("isfinite(", result.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void NormalizeUtcOffset_AllDateTimeKinds_ReturnsUtcOffset(DateTimeKind kind)
    {
        var input = DateTime.SpecifyKind(new DateTime(2026, 6, 15, 12, 0, 0), kind);
        var normalized = DuckDBFeatureDataAccess.NormalizeUtcOffset(input);

        Assert.Equal(TimeSpan.Zero, normalized.Offset);
        if (kind == DateTimeKind.Local)
        {
            Assert.Equal(input.ToUniversalTime(), normalized.UtcDateTime);
        }
        else
        {
            Assert.Equal(DateTime.SpecifyKind(input, DateTimeKind.Utc), normalized.UtcDateTime);
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Snowflake.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;

namespace Honua.Db.Snowflake.Tests;

public partial class SnowflakeFeatureQueryBuilderTests
{
    [Fact]
    public void BuildQueries_EnforcedSqlFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            EnforcedSqlFilter = new Honua.Core.Queries.Filters.SqlFragment("tenant_id = @p0", [42])
        };

        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, ["NAME"]));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildCountQuery(BuildMapping(), query, ["NAME"]));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildObjectIdsQuery(BuildMapping(), query, ["NAME"]));
        Assert.Throws<NotSupportedException>(() => SnowflakeFeatureQueryBuilder.BuildExtentQuery(BuildMapping(), query, ["NAME"]));
    }

    [Theory]
    [InlineData("eo:cloud_cover")]
    [InlineData("owner.name")]
    [InlineData("cloud-cover")]
    public void BuildSelectQuery_ExtendedAttributeFieldName_QuotesAttributeIdentifier(string fieldName)
    {
        var query = new FeatureQuery
        {
            OrderBy = [OrderByClause.Asc(fieldName)],
            TextSearch = new FeatureTextSearch([fieldName], [new FeatureSearchTerm[] { new("clear", false) }])
        };

        var result = SnowflakeFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, [fieldName]);

        Assert.Contains($"\"{fieldName}\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains($"ORDER BY \"{fieldName}\" ASC", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildQueries_UndeclaredFieldReference_ThrowsArgumentException()
    {
        string[] declared = ["NAME", "AREA"];

        Assert.Throws<ArgumentException>(() => SnowflakeFeatureQueryBuilder.BuildSelectQuery(
            BuildMapping(), new FeatureQuery { Where = "SECRET_COL = 'x'" }, declared));
        Assert.Throws<ArgumentException>(() => SnowflakeFeatureQueryBuilder.BuildSelectQuery(
            BuildMapping(), new FeatureQuery { OrderBy = [OrderByClause.Asc("SECRET_COL")] }, declared));
        Assert.Throws<ArgumentException>(() => SnowflakeFeatureQueryBuilder.BuildStatistics(
            BuildMapping(),
            new FeatureQuery
            {
                OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Sum, OnStatisticField = "SECRET_COL", OutStatisticFieldName = "S" }]
            },
            declared));
        Assert.Throws<ArgumentException>(() => SnowflakeFeatureQueryBuilder.BuildStatistics(
            BuildMapping(),
            new FeatureQuery
            {
                OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "OBJECTID", OutStatisticFieldName = "N" }],
                GroupByFields = ["SECRET_COL"]
            },
            declared));
    }

    [UnitTest]
    public void BuildStatistics_OrderByGroupByFieldWithDifferentCasing_QuotesCanonicalDeclaredColumnName()
    {
        string[] declared = ["Region", "AREA"];
        var query = new FeatureQuery
        {
            GroupByFields = ["region"],
            OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Sum, OnStatisticField = "area", OutStatisticFieldName = "total_area" }],
            OrderBy = [OrderByClause.Asc("REGION")]
        };

        var result = SnowflakeFeatureQueryBuilder.BuildStatistics(BuildMapping(), query, declared);

        Assert.Contains("GROUP BY \"Region\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY \"Region\" ASC", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY \"region\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY \"REGION\"", result.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildStatistics_PagedAndOrderedByAStatistic_BreaksTiesByTheMissingGroupFields()
    {
        string[] declared = ["Region", "Kind", "AREA"];
        var query = new FeatureQuery
        {
            GroupByFields = ["Region", "Kind"],
            OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "AREA", OutStatisticFieldName = "CNT" }],
            OrderBy = [OrderByClause.Desc("CNT"), OrderByClause.Desc("Kind")],
            Limit = 2,
            Offset = 2
        };

        var result = SnowflakeFeatureQueryBuilder.BuildStatistics(BuildMapping(), query, declared);

        Assert.Contains("ORDER BY \"CNT\" DESC, \"Kind\" DESC, \"Region\" ASC", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildQueries_NegativeLimit_ClampsLimitToZero()
    {
        var query = new FeatureQuery { Limit = -5 };
        string[] declared = ["NAME", "AREA"];

        var select = SnowflakeFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, declared);
        var ids = SnowflakeFeatureQueryBuilder.BuildObjectIdsQuery(BuildMapping(), query, declared);
        var stats = SnowflakeFeatureQueryBuilder.BuildStatistics(
            BuildMapping(),
            new FeatureQuery
            {
                Limit = -5,
                OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "OBJECTID", OutStatisticFieldName = "CNT" }]
            },
            declared);

        Assert.Contains("LIMIT 0", select.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("LIMIT -5", select.Sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT 0", ids.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("LIMIT -5", ids.Sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT 0", stats.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("LIMIT -5", stats.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildH3AggregationQuery_EwkbPolyfillGeometry_StripsEmbeddedSrid()
    {
        // Little-endian EWKB Point with SRID flag (0x20000001) and SRID 4326.
        var ewkb = new byte[25];
        ewkb[0] = 1;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(1), 0x20000001u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(5), 4326u);
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(9), -157.85);
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(17), 21.31);

        var result = SnowflakeFeatureQueryBuilder.BuildH3AggregationQuery(
            BuildMapping(),
            new FeatureQuery(),
            new H3AggregationQuery
            {
                Resolution = 5,
                PolyfillGeometry = ewkb,
                PolyfillSrid = 4326,
            });

        var bound = Assert.IsType<byte[]>(result.WhereParameters[0]);
        Assert.Equal(21, bound.Length);
        Assert.Equal(1u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bound.AsSpan(1)));
    }
}

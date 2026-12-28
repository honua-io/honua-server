// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Snowflake.Features.FeatureStore.Services;

namespace Honua.Db.Snowflake.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SnowflakeWave18AuditTests
{
    private static SnowflakeLayerMapping BuildMapping()
        => SnowflakeLayerMapping.FromStorage(
            7,
            new LayerStorageMapping(
                TableName: "PARCELS",
                SchemaName: "PUBLIC",
                CatalogName: null,
                DatabaseName: "ANALYTICS",
                PrimaryKeyColumn: "OBJECTID",
                GeometryColumn: "SHAPE",
                StorageSrid: 4326,
                ProviderOptions: new Dictionary<string, string>
                {
                    [SnowflakeProviderOptions.GeometryType] = "geography",
                }));

    [Theory]
    [InlineData(StatisticType.Stddev)]
    [InlineData(StatisticType.Var)]
    public void BuildH3AggregationQuery_KRingWithStddevOrVar_ThrowsNotSupported(StatisticType statType)
    {
        var h3Query = new H3AggregationQuery
        {
            Resolution = 6,
            KRingDistance = 1,
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = statType,
                OnStatisticField = "AREA",
                OutStatisticFieldName = "AREA_STAT",
            }),
        };

        Assert.Throws<NotSupportedException>(() =>
            SnowflakeFeatureQueryBuilder.BuildH3AggregationQuery(BuildMapping(), new FeatureQuery(), h3Query));
    }

    [Fact]
    public void BuildSelectQuery_ParametersPlusObjectIdsExceedLimit_ThrowsNotSupported()
    {
        var ids = Enumerable.Range(1, 16_000).Select(i => (long)i).ToImmutableArray();
        var query = new FeatureQuery
        {
            Where = "AREA > 10",
            ObjectIds = ids,
        };

        Assert.Throws<NotSupportedException>(() =>
            SnowflakeFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, ["AREA"]));
    }
}

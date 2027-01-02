// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Db.Postgres.Features.FeatureStore.Services;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class FeatureQueryBuilderH3SummaryTests
{
    [Fact]
    public void BuildH3AggregationQuery_KRingWithMaxCells_OrdersByCountDescendingAndNeighborBeforeLimit()
    {
        var queryBuilder = CreateQueryBuilder();
        var h3Query = new H3AggregationQuery
        {
            Resolution = 7,
            KRingDistance = 1,
            MaxCells = 25,
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Sum,
                    OnStatisticField = "population",
                    OutStatisticFieldName = "pop_sum"
                })
        };

        var result = queryBuilder.BuildH3AggregationQuery(layerId: 1, new FeatureQuery(), h3Query);

        result.Sql.Should().Contain("GROUP BY neighbor ORDER BY SUM(a.\"_h3_count\") DESC, neighbor ASC LIMIT");
    }

    [Fact]
    public void BuildH3AggregationQuery_KRingWithAvgStddevVar_ComputesExactPooledStatistics()
    {
        var queryBuilder = CreateQueryBuilder();
        var h3Query = new H3AggregationQuery
        {
            Resolution = 7,
            KRingDistance = 1,
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Avg,
                    OnStatisticField = "score",
                    OutStatisticFieldName = "avg_score"
                },
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Stddev,
                    OnStatisticField = "score",
                    OutStatisticFieldName = "stddev_score"
                },
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Var,
                    OnStatisticField = "score",
                    OutStatisticFieldName = "var_score"
                })
        };

        var result = queryBuilder.BuildH3AggregationQuery(layerId: 1, new FeatureQuery(), h3Query);

        result.Sql.Should().NotContain("AVG(a.\"avg_score\")");
        result.Sql.Should().NotContain("AVG(a.\"stddev_score\")");
        result.Sql.Should().NotContain("AVG(a.\"var_score\")");
        result.Sql.Should().Contain("SQRT(GREATEST(0");
    }

    [Fact]
    public void BuildH3TileQuery_WidensSourceFilterAndFiltersGroupedCellsToBufferedTile()
    {
        var queryBuilder = CreateQueryBuilder();
        var result = queryBuilder.BuildH3TileQuery(
            layerId: 1,
            x: 1,
            y: 1,
            z: 4,
            resolution: 4,
            query: new FeatureQuery { SpatialReferenceSrid = 4326 },
            tileOptions: new TileOptions { TileBuffer = 0, TileExtent = 4096 },
            tileLimits: new TileLimits { MaxFeaturesPerTile = 100 });

        result.Sql.Should().Contain("HAVING ST_Intersects(");
        result.WhereParameters.Should().Contain(parameter => parameter is double && (double)parameter > 0d);
    }

    [Theory]
    [InlineData(2, 1, 1)]
    [InlineData(3, 1, 1)]
    [InlineData(4, 2, 2)]
    public void ComputeH3MaxCellDiameterWebMercator_NearThePole_CoversACellReachingPolewardOfTheTile(int z, int y, int resolution)
    {
        var tile = TileMath.GetTileBounds(0, y, z);
        var (_, tileTop) = WebMercatorMath.WebMercatorToLonLat(0d, tile.YMax);
        double[] averageEdgeKilometers = [1281.256, 483.056, 182.513];
        var cellReachDegrees = 2d * averageEdgeKilometers[resolution] / 111.2d;
        var cellTop = MercatorY(Math.Min(tileTop + cellReachDegrees, 85.05d));

        var buffer = FeatureQueryBuilder.ComputeH3MaxCellDiameterWebMercator(resolution, tile.YMin, tile.YMax);

        buffer.Should().BeGreaterThanOrEqualTo(cellTop - tile.YMax);
    }

    private static double MercatorY(double latitude)
        => 6_378_137d * Math.Log(Math.Tan(Math.PI / 4d + latitude * Math.PI / 360d));
}

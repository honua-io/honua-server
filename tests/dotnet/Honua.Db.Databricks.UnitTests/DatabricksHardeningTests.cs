// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Databricks.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.Infrastructure;

namespace Honua.Db.Databricks.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public class DatabricksHardeningTests
{
    private static DatabricksLayerMapping CreateMapping() => new()
    {
        LayerId = 1,
        Table = "parcels",
        Catalog = "main",
        Schema = "gis",
        GeometryColumn = "geom",
        PrimaryKeyColumn = "id",
        Srid = 4326,
        GeometryType = GeometryType.Polygon,
        AttributeColumns = ["name", "owner"],
    };

    [Fact]
    public void BuildSelect_NegativeLimit_EmitsLimitZeroInsteadOfUnboundedScan()
    {
        var query = new FeatureQuery { Limit = -1 };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(CreateMapping(), query);

        Assert.Contains("LIMIT 0", statement.Sql, StringComparison.Ordinal);
    }

    public static TheoryData<double[]> NonFiniteEnvelopes => new()
    {
        new[] { double.NaN, -5d, 10d, 5d },
        new[] { -10d, double.PositiveInfinity, 10d, 5d },
        new[] { -10d, -5d, double.NegativeInfinity, 5d },
        new[] { -10d, -5d, 10d, double.NaN },
    };

    [Theory]
    [MemberData(nameof(NonFiniteEnvelopes))]
    public void BuildSelect_NonFiniteEnvelopeCoordinate_ThrowsArgumentException(double[] bounds)
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [1, 2, 3, 4],
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326,
                isSimpleEnvelope: true,
                allowEnvelopeOnly: true,
                envelopeMinX: bounds[0],
                envelopeMinY: bounds[1],
                envelopeMaxX: bounds[2],
                envelopeMaxY: bounds[3]),
        };

        Assert.Throws<ArgumentException>(() => DatabricksFeatureQueryBuilder.BuildSelect(CreateMapping(), query));
    }

    [Fact]
    public void BuildSelect_UndeclaredOrderByField_ThrowsArgumentException()
    {
        var query = new FeatureQuery { OrderBy = [OrderByClause.Asc("secret_col")] };

        Assert.Throws<ArgumentException>(() => DatabricksFeatureQueryBuilder.BuildSelect(CreateMapping(), query));
    }

    [Fact]
    public void BuildStatistics_UndeclaredGroupByField_ThrowsArgumentException()
    {
        var query = new FeatureQuery
        {
            GroupByFields = ["secret_col"],
            OutStatistics =
            [
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "owner",
                    OutStatisticFieldName = "cnt",
                },
            ],
        };

        Assert.Throws<ArgumentException>(() => DatabricksFeatureQueryBuilder.BuildStatistics(CreateMapping(), query));
    }

    [Fact]
    public void BuildStatistics_UndeclaredStatisticField_ThrowsArgumentException()
    {
        var query = new FeatureQuery
        {
            OutStatistics =
            [
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Sum,
                    OnStatisticField = "secret_col",
                    OutStatisticFieldName = "total",
                },
            ],
        };

        Assert.Throws<ArgumentException>(() => DatabricksFeatureQueryBuilder.BuildStatistics(CreateMapping(), query));
    }

    [Fact]
    public void BuildH3Aggregation_UndeclaredStatisticField_ThrowsArgumentException()
    {
        var h3 = new H3AggregationQuery
        {
            Resolution = 5,
            OutStatistics =
            [
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Sum,
                    OnStatisticField = "secret_col",
                    OutStatisticFieldName = "total",
                },
            ],
        };

        Assert.Throws<ArgumentException>(
            () => DatabricksFeatureQueryBuilder.BuildH3Aggregation(CreateMapping(), new FeatureQuery(), h3));
    }
}

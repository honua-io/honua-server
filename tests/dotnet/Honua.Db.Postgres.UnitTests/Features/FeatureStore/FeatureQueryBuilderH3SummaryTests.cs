// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.ObjectPool;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed partial class FeatureQueryBuilderH3SummaryTests
{
    [Fact]
    public void BuildH3AggregationQuery_WithSdkSummaryDefinitions_EmitsMetricAndBucketSummaryColumns()
    {
        var queryBuilder = CreateQueryBuilder();
        var h3Query = new H3AggregationQuery
        {
            Resolution = 7,
            SummaryDefinitions = ImmutableArray.Create(
                new SpatialAggregationSummaryDefinition
                {
                    Id = "featureCount",
                    Kind = SpatialAggregationSummaryKind.Count
                },
                new SpatialAggregationSummaryDefinition
                {
                    Id = "populationSum",
                    Kind = SpatialAggregationSummaryKind.Sum,
                    Field = "population",
                    FieldType = MetadataV2FieldType.Integer
                },
                new SpatialAggregationSummaryDefinition
                {
                    Id = "byStatus",
                    Kind = SpatialAggregationSummaryKind.Category,
                    Field = "status",
                    CategoryBuckets = ImmutableArray.Create(
                        new SpatialAggregationCategoryBucketDefinition { Value = "open", Label = "Open" },
                        new SpatialAggregationCategoryBucketDefinition { Value = "closed", Label = "Closed" })
                },
                new SpatialAggregationSummaryDefinition
                {
                    Id = "scoreHistogram",
                    Kind = SpatialAggregationSummaryKind.Histogram,
                    Field = "score",
                    FieldType = MetadataV2FieldType.Double,
                    HistogramBins = 2,
                    HistogramMin = 0,
                    HistogramMax = 100
                },
                new SpatialAggregationSummaryDefinition
                {
                    Id = "riskRanges",
                    Kind = SpatialAggregationSummaryKind.Range,
                    Field = "risk",
                    FieldType = MetadataV2FieldType.Double,
                    Ranges = ImmutableArray.Create(
                        new SpatialAggregationRangeBucketDefinition
                        {
                            Id = "low",
                            Label = "Low",
                            Min = 0,
                            Max = 50,
                            IncludeMin = true,
                            IncludeMax = false
                        },
                        new SpatialAggregationRangeBucketDefinition
                        {
                            Id = "high",
                            Label = "High",
                            Min = 50,
                            Max = 100,
                            IncludeMin = true,
                            IncludeMax = true
                        })
                })
        };

        var result = queryBuilder.BuildH3AggregationQuery(layerId: 1, new FeatureQuery(), h3Query);

        result.Sql.Should().Contain("COUNT(objectid) AS \"featureCount\"");
        result.Sql.Should().Contain("SUM((attributes->>'population')::numeric) AS \"populationSum\"");
        result.Sql.Should().Contain("jsonb_build_object('kind', 'category'");
        result.Sql.Should().Contain("AS \"byStatus\"");
        result.Sql.Should().Contain("jsonb_build_object('kind', 'histogram'");
        result.Sql.Should().Contain("AS \"scoreHistogram\"");
        result.Sql.Should().Contain("jsonb_build_object('kind', 'range'");
        result.Sql.Should().Contain("AS \"riskRanges\"");
        result.Sql.Should().Contain("'otherCount'");
        result.Sql.Should().Contain("'nullCount'");
        result.Sql.Should().Contain("'includeMax', true");
        result.WhereParameters.Should().Contain("open");
        result.WhereParameters.Should().Contain("closed");
        result.WhereParameters.Should().Contain("low");
        result.WhereParameters.Should().Contain("high");
    }

    [Fact]
    public void BuildH3AggregationQuery_WithSdkSummaryDefinitions_ReaggregatesMetricSummariesForKRing()
    {
        var queryBuilder = CreateQueryBuilder();
        var h3Query = new H3AggregationQuery
        {
            Resolution = 7,
            KRingDistance = 1,
            SummaryDefinitions = ImmutableArray.Create(
                new SpatialAggregationSummaryDefinition
                {
                    Id = "featureCount",
                    Kind = SpatialAggregationSummaryKind.Count
                },
                new SpatialAggregationSummaryDefinition
                {
                    Id = "maxScore",
                    Kind = SpatialAggregationSummaryKind.Max,
                    Field = "score",
                    FieldType = MetadataV2FieldType.Double
                })
        };

        var result = queryBuilder.BuildH3AggregationQuery(layerId: 1, new FeatureQuery(), h3Query);

        result.Sql.Should().Contain("WITH aggregated AS (");
        result.Sql.Should().Contain("SUM(a.\"featureCount\") AS \"featureCount\"");
        result.Sql.Should().Contain("MAX(a.\"maxScore\") AS \"maxScore\"");
        result.Sql.Should().Contain("LATERAL h3_grid_disk");
    }

    [Fact]
    public void BuildH3AggregationQuery_WithPolyfillGeometry_DumpsPolygonsAndPassesInteriorRingHoles()
    {
        var queryBuilder = CreateQueryBuilder();
        var h3Query = new H3AggregationQuery
        {
            Resolution = 7,
            PolyfillGeometry = [0x01, 0x03, 0x00, 0x00, 0x00],
            PolyfillSrid = 3857,
            KRingDistance = 1
        };

        var result = queryBuilder.BuildH3AggregationQuery(layerId: 1, new FeatureQuery { SpatialReferenceSrid = 4326 }, h3Query);

        result.Sql.Should().Contain("WITH polyfill_cells AS (");
        result.Sql.Should().Contain("ST_MakePolygon(ST_ExteriorRing(poly.geom))::polygon");
        result.Sql.Should().Contain("ARRAY(SELECT ST_MakePolygon(ST_InteriorRingN(poly.geom, ring_index))::polygon FROM generate_series(1, ST_NumInteriorRings(poly.geom)) AS ring_index)");
        result.Sql.Should().Contain("FROM ST_Dump(ST_Transform(ST_SetSRID(ST_GeomFromWKB($3), 3857), 4326)) AS poly WHERE ST_Dimension(poly.geom) = 2");
        result.Sql.Should().Contain(", aggregated AS (SELECT _h3cell::text AS \"cellIndex\"");
    }

    [Fact]
    public void BuildH3TileQuery_ClampsBufferedEnvelopeToWorldAndClampsPolarLatitude()
    {
        var queryBuilder = CreateQueryBuilder();
        var result = queryBuilder.BuildH3TileQuery(
            layerId: 1,
            x: 0,
            y: 0,
            z: 0,
            resolution: 2,
            query: new FeatureQuery { SpatialReferenceSrid = 4326 },
            tileOptions: new Honua.Core.Features.Tiles.TileOptions { TileBuffer = 256, TileExtent = 4096 },
            tileLimits: new Honua.Core.Configuration.TileLimits { MaxFeaturesPerTile = 0 });

        result.Sql.Should().Contain("ST_Intersection(ST_Expand(ST_TileEnvelope($2, $3, $4), $5), ST_TileEnvelope(0, 0, 0))");
        result.Sql.Should().Contain("ST_ClipByBox2D(ST_SetSRID(h3_cell_to_boundary(_h3cell)::geometry, 4326), ST_MakeEnvelope(-180, -85.0511287798066, 180, 85.0511287798066, 4326))");
    }

    [Theory]
    [InlineData(double.NaN, 10d)]
    [InlineData(double.NegativeInfinity, 10d)]
    [InlineData(0d, double.PositiveInfinity)]
    [InlineData(0d, double.NaN)]
    public void BuildH3AggregationQuery_RangeWithNonFiniteBound_ThrowsArgumentException(double min, double max)
    {
        var queryBuilder = CreateQueryBuilder();
        var h3Query = new H3AggregationQuery
        {
            Resolution = 7,
            SummaryDefinitions = ImmutableArray.Create(
                new SpatialAggregationSummaryDefinition
                {
                    Id = "riskRanges",
                    Kind = SpatialAggregationSummaryKind.Range,
                    Field = "risk",
                    Ranges = ImmutableArray.Create(
                        new SpatialAggregationRangeBucketDefinition
                        {
                            Id = "bad",
                            Min = min,
                            Max = max
                        })
                })
        };

        var act = () => queryBuilder.BuildH3AggregationQuery(layerId: 1, new FeatureQuery(), h3Query);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void BuildH3AggregationQuery_HistogramWithOverflowingFiniteSpan_ThrowsArgumentException()
    {
        var queryBuilder = CreateQueryBuilder();
        var h3Query = new H3AggregationQuery
        {
            Resolution = 7,
            SummaryDefinitions = ImmutableArray.Create(
                new SpatialAggregationSummaryDefinition
                {
                    Id = "scoreHistogram",
                    Kind = SpatialAggregationSummaryKind.Histogram,
                    Field = "score",
                    HistogramBins = 2,
                    HistogramMin = -1e308,
                    HistogramMax = 1e308
                })
        };

        var act = () => queryBuilder.BuildH3AggregationQuery(layerId: 1, new FeatureQuery(), h3Query);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void BuildH3AggregationQuery_SingleValueHistogramBounds_EmitsSingleClosedBucketSql()
    {
        var queryBuilder = CreateQueryBuilder();
        var h3Query = new H3AggregationQuery
        {
            Resolution = 7,
            SummaryDefinitions = ImmutableArray.Create(
                new SpatialAggregationSummaryDefinition
                {
                    Id = "ratingHistogram",
                    Kind = SpatialAggregationSummaryKind.Histogram,
                    Field = "rating",
                    HistogramBins = 4,
                    HistogramMin = 5d,
                    HistogramMax = 5d
                })
        };

        var result = queryBuilder.BuildH3AggregationQuery(layerId: 1, new FeatureQuery(), h3Query);

        result.Sql.Should().Contain("jsonb_build_object('min', 5, 'max', 5, 'count', COUNT(*) FILTER (WHERE NULLIF((attributes->>'rating')::text, '')::numeric >= 5 AND NULLIF((attributes->>'rating')::text, '')::numeric <= 5), 'includeMin', true, 'includeMax', true)");
        result.Sql.Split("jsonb_build_object('min',").Should().HaveCount(2);
    }

    private static FeatureQueryBuilder CreateQueryBuilder()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        return new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);
    }
}

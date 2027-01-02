// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class FeatureQueryBuilderH3SummaryTests
{
    [Fact]
    public void BuildH3AggregationQuery_HistogramAndRangeSummaries_UseNullIfForEmptyJsonbStrings()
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
                            Min = 0,
                            Max = 50
                        })
                })
        };

        var result = queryBuilder.BuildH3AggregationQuery(layerId: 1, new FeatureQuery(), h3Query);

        result.Sql.Should().Contain("NULLIF((attributes->>'score')::text, '')::numeric");
        result.Sql.Should().Contain("NULLIF((attributes->>'risk')::text, '')::numeric");
    }
}

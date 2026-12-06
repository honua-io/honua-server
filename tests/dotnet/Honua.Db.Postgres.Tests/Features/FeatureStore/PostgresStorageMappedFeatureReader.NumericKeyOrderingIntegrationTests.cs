// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

// Distinct values and grouped statistics on a JSONB numeric field order and key by number, not text.
public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryPageAsync_DistinctOrderedByJsonbIntegerAscending_SortsNumerically()
    {
        var reader = await CreatePopulationDocumentReaderAsync();

        var page = await reader.QueryPageAsync(1, DistinctPopulationQuery(new OrderByClause("population")));

        ReadPopulations(page.Items).Should().Equal(2L, 10L, 100L);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryPageAsync_DistinctTopOneByJsonbIntegerDescending_ReturnsLargestValue()
    {
        var reader = await CreatePopulationDocumentReaderAsync();

        var page = await reader.QueryPageAsync(1, DistinctPopulationQuery(new OrderByClause("population", false)) with { Limit = 1 });

        ReadPopulations(page.Items).Should().Equal(100L);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryStatisticsAsync_GroupedByJsonbInteger_ReturnsNumericKeysInNumericOrder()
    {
        var reader = await CreatePopulationDocumentReaderAsync(2, 10, 10);
        var query = new FeatureQuery
        {
            GroupByFields = ["population"],
            OrderBy = [new OrderByClause("population")],
            OutStatistics =
            [
                new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "objectid", OutStatisticFieldName = "row_count" }
            ],
        };

        var rows = await reader.QueryStatisticsAsync(1, query, CancellationToken.None);

        rows.Select(static row => row["population"]).Should().Equal(2L, 10L);
        rows.Select(static row => Convert.ToInt64(row["row_count"], CultureInfo.InvariantCulture)).Should().Equal(1L, 2L);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryStatisticsAsync_GroupedByJsonbIntegerWithIrregularText_MergesNumbersAndNullsTheRest()
    {
        await _fixture.ExecuteAsync($"""
            TRUNCATE {_schema}.cities;
            INSERT INTO {_schema}.cities (objectid, attributes) VALUES
                (10, jsonb_build_object('population', 2)),
                (11, jsonb_build_object('population', '2.0')),
                (12, jsonb_build_object('population', 'unknown')),
                (13, jsonb_build_object('population', ''));
            """);
        var reader = CreateReader(attributesColumn: "attributes");
        var query = new FeatureQuery
        {
            GroupByFields = ["population"],
            OrderBy = [new OrderByClause("population")],
            OutStatistics =
            [
                new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "objectid", OutStatisticFieldName = "row_count" }
            ],
        };

        var rows = await reader.QueryStatisticsAsync(1, query, CancellationToken.None);

        rows.Select(static row => row["population"]).Should().Equal(2L, null);
        rows.Select(static row => Convert.ToInt64(row["row_count"], CultureInfo.InvariantCulture)).Should().Equal(2L, 2L);
    }

    private static FeatureQuery DistinctPopulationQuery(OrderByClause order) => new()
    {
        Distinct = true,
        OutFields = ["population"],
        OrderBy = [order],
    };

    private static IEnumerable<long> ReadPopulations(IEnumerable<Feature> features)
        => features.Select(static feature => Convert.ToInt64(feature.Attributes["population"], CultureInfo.InvariantCulture));

    private async Task<PostgresStorageMappedFeatureReader> CreatePopulationDocumentReaderAsync(params int[] populations)
    {
        var values = populations.Length == 0 ? [100, 2, 10] : populations;
        var rows = string.Join(", ", values.Select((population, index) => string.Create(
            CultureInfo.InvariantCulture, $"({index + 10}, jsonb_build_object('population', {population}))")));
        await _fixture.ExecuteAsync($"""
            TRUNCATE {_schema}.cities;
            INSERT INTO {_schema}.cities (objectid, attributes) VALUES {rows};
            """);
        return CreateReader(attributesColumn: "attributes");
    }
}

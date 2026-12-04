// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

// Distinct values and statistics on a document store's declared key read the row keys.
public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryPageAsync_DistinctOnTheDocumentStoreKey_ReturnsEachRowKey()
    {
        var reader = await CreateStaleKeyDocumentReaderAsync();

        var page = await reader.QueryPageAsync(1, new FeatureQuery { Distinct = true, OutFields = ["id"] });

        page.Items.Select(static feature => Convert.ToInt64(feature.Attributes["id"], CultureInfo.InvariantCulture))
            .Order().Should().Equal(1L, 2L);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryStatisticsAsync_GroupedByTheDocumentStoreKey_GroupsByRowKey()
    {
        var reader = await CreateStaleKeyDocumentReaderAsync();
        var query = new FeatureQuery
        {
            GroupByFields = ["id"],
            OutStatistics =
            [
                new StatisticDefinition { StatisticType = StatisticType.Max, OnStatisticField = "id", OutStatisticFieldName = "max_id" }
            ],
        };

        var rows = await reader.QueryStatisticsAsync(1, query, CancellationToken.None);

        rows.Select(static row => Convert.ToInt64(row["id"], CultureInfo.InvariantCulture)).Order().Should().Equal(1L, 2L);
        rows.Select(static row => Convert.ToInt64(row["max_id"], CultureInfo.InvariantCulture)).Order().Should().Equal(1L, 2L);
    }

    private async Task<PostgresStorageMappedFeatureReader> CreateStaleKeyDocumentReaderAsync()
    {
        await _fixture.ExecuteAsync($"""
            UPDATE {_schema}.cities SET attributes = jsonb_build_object('id', 7, 'name', name);
            """);
        return CreateReader(
            attributesColumn: "attributes",
            semanticPrimaryId: true,
            additionalFields: [new() { Name = "id", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] }]);
    }
}

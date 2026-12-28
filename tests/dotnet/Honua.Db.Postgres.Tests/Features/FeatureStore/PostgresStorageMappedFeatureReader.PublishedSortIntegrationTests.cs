// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    [IntegrationTheory]
    [Operation(Operations.Query)]
    [InlineData(ListSortDirection.Ascending, 2L)]
    [InlineData(ListSortDirection.Descending, 1L)]
    public async Task QueryPageAsync_ShadowedSortName_OrdersByPublishedField(
        ListSortDirection direction, long firstId)
    {
        var reader = await CreateShadowedSortReaderAsync();
        var query = new FeatureQuery
        {
            Limit = 1,
            OrderBy = [new OrderByClause("priority", direction == ListSortDirection.Ascending, MetadataV2FieldType.Integer)],
            EnforcedMaskedFields = ["staff_priority"]
        };

        var page = await reader.QueryPageAsync(1, query);

        var row = page.Items.Should().ContainSingle().Which;
        row.Id.Should().Be(firstId);
        row.Attributes.Should().ContainKey("priority").And.NotContainKey("staff_priority");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryPageAsync_SortColumnDiffersFromKeyOnlyByCase_BreaksTiesByPrimaryKey()
    {
        await _fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.cities ADD COLUMN "OBJECTID" integer DEFAULT 2;
            INSERT INTO {_schema}.cities (objectid, "OBJECTID") VALUES (4, 1), (3, 1);
            """);
        var reader = CreateReader(additionalFields:
        [
            new() { Name = "priority", SourceColumn = "OBJECTID", Type = MetadataV2FieldType.Integer }
        ]);
        var query = new FeatureQuery
        {
            Limit = 1,
            OrderBy = [OrderByClause.Asc("priority")]
        };

        var first = await reader.QueryPageAsync(1, query);
        var second = await reader.QueryPageAsync(1, query with { Offset = 1 });

        first.Items.Should().ContainSingle().Which.Id.Should().Be(3L);
        second.Items.Should().ContainSingle().Which.Id.Should().Be(4L);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryPageAsync_ShadowedSortName_RejectsMaskedPublishedField()
    {
        var reader = await CreateShadowedSortReaderAsync();
        var query = new FeatureQuery
        {
            OrderBy = [OrderByClause.Asc("priority")],
            EnforcedMaskedFields = ["PRIORITY"]
        };

        var error = await Assert.ThrowsAsync<MaskedFieldReferenceException>(() => reader.QueryPageAsync(1, query));

        error.Surface.Should().Be("orderByFields");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryPageAsync_ShadowedSortName_PreservesPhysicalColumnInEnforcedFilter()
    {
        var reader = await CreateShadowedSortReaderAsync();
        var query = new FeatureQuery
        {
            OrderBy = [OrderByClause.Asc("priority")],
            EnforcedSqlFilter = new SqlFragment("\"priority\" = @p0", [1]),
            EnforcedMaskedFields = ["staff_priority"]
        };

        var page = await reader.QueryPageAsync(1, query);

        page.Items.Should().ContainSingle().Which.Id.Should().Be(1L);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryPageAsync_ShadowedField_CallerFilterReadsVisibleColumnWithoutLeakingMaskedColumn()
    {
        var reader = await CreateShadowedSortReaderAsync();

        var fromSqlFilter = await reader.QueryPageAsync(1, new FeatureQuery
        {
            SqlFilter = new SqlFragment("\"priority\" = @p0", [1]),
            EnforcedMaskedFields = ["staff_priority"]
        });
        var fromWhere = await reader.QueryPageAsync(1, new FeatureQuery
        {
            Where = "priority = 1",
            EnforcedMaskedFields = ["staff_priority"]
        });

        fromSqlFilter.Items.Should().ContainSingle().Which.Id.Should().Be(2L);
        fromWhere.Items.Should().ContainSingle().Which.Id.Should().Be(2L);
        fromSqlFilter.Items[0].Attributes.Should().ContainKey("priority").And.NotContainKey("staff_priority");

        var maskedFilter = () => reader.QueryPageAsync(1, new FeatureQuery
        {
            Where = "staff_priority = 1",
            EnforcedMaskedFields = ["staff_priority"]
        });
        await maskedFilter.Should().ThrowAsync<MaskedFieldReferenceException>();
    }

    private async Task<PostgresStorageMappedFeatureReader> CreateShadowedSortReaderAsync()
    {
        await _fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.cities ADD COLUMN priority integer, ADD COLUMN display_priority integer;
            UPDATE {_schema}.cities SET priority = objectid, display_priority = 3 - objectid;
            """);
        return CreateReader(additionalFields:
        [
            new() { Name = "staff_priority", SourceColumn = "priority", Type = MetadataV2FieldType.Integer },
            new() { Name = "priority", SourceColumn = "display_priority", Type = MetadataV2FieldType.Integer }
        ]);
    }
}

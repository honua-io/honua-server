// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Formats;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

// In a document store the declared integer public id is the row key, even beside an attribute
// that carries another value under a name the store also uses for its key.
public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task GetMvtTileAsync_LegacyDocumentObjectId_MatchesFeatureProjection()
    {
        await _fixture.ExecuteAsync($"""
            UPDATE {_schema}.cities SET attributes = jsonb_build_object('objectid', objectid + 41);
            ALTER TABLE {_schema}.cities RENAME COLUMN objectid TO row_key;
            """);
        var reader = CreateReader(
            attributesColumn: "attributes",
            primaryKeyColumn: "row_key",
            semanticPrimaryId: true,
            additionalFields: [new() { Name = "objectid", Type = MetadataV2FieldType.BigInteger }]);
        var query = new FeatureQuery { ExportTextObjectIdField = "objectid" };

        var rows = await reader.QueryPageAsync(1, query);
        var tile = await reader.GetMvtTileAsync(1, 0, 0, 0, query, new TileOptions(), new TileLimits());

        var rowIds = rows.Items.Select(row => Convert.ToString(row.Attributes["objectid"], CultureInfo.InvariantCulture));
        rowIds.Should().BeEquivalentTo(new[] { "42", "43" });
        MvtTileDecoder.Decode(tile!).Layer("layer").Features
            .Select(feature => feature.Attributes["objectid"].Should().BeOfType<string>().Which)
            .Should().BeEquivalentTo(rowIds);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryPageAsync_IdFilterBesideAnObjectIdAttribute_MatchesTheRowKey()
    {
        var reader = await CreateDocumentKeyReaderAsync("id", "objectid");
        var byKey = await QueryIdsAsync(reader, "NULLIF(\"attributes\" ->> 'id', '')::bigint = @p0", 2L);
        var byAttributeValue = await QueryIdsAsync(reader, "NULLIF(\"attributes\" ->> 'id', '')::bigint = @p0", 101L);
        var byObjectIdAttribute = await QueryIdsAsync(reader, "NULLIF(\"attributes\" ->> 'objectid', '')::bigint = @p0", 101L);

        byKey.Should().Equal(2L);
        byAttributeValue.Should().BeEmpty();
        byObjectIdAttribute.Should().Equal(1L);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryObjectIdsAsync_PublicIdNamedLikeTheDocumentColumn_FiltersSortsAndReturnsTheRowKeys()
    {
        var reader = await CreateDocumentKeyReaderAsync("attributes", "objectid");
        var query = new FeatureQuery
        {
            PublicIdAttributeName = "attributes",
            ReturnPublicObjectIds = true,
            SqlFilter = new SqlFragment("NULLIF(\"attributes\" ->> 'attributes', '')::bigint >= @p0", [1L]),
            OrderBy = [new OrderByClause("attributes", false)],
        };

        var publicIds = await reader.QueryObjectIdsAsync(1, query);

        publicIds.Should().Equal(2L, 1L);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task QueryPageAsync_JsonPredicateBesideAPublicIdNamedLikeTheDocumentColumn_ReadsTheDocument()
    {
        var reader = await CreateDocumentKeyReaderAsync("attributes", "objectid");

        var matched = await QueryIdsAsync(reader, "jsonb_typeof(\"attributes\" -> 'name') = 'string' AND \"attributes\" #>> '{objectid}' <> @p0::text", 101L);

        matched.Should().Equal(2L);
    }

    private async Task<long[]> QueryIdsAsync(PostgresStorageMappedFeatureReader reader, string predicate, long value)
    {
        var page = await reader.QueryPageAsync(1, new FeatureQuery { SqlFilter = new SqlFragment(predicate, [value]) });
        return page.Items.Select(static feature => feature.Id).Order().ToArray();
    }

    private async Task<PostgresStorageMappedFeatureReader> CreateDocumentKeyReaderAsync(string publicIdName, string attributeName)
    {
        await _fixture.ExecuteAsync($"""
            UPDATE {_schema}.cities SET attributes = jsonb_build_object('{attributeName}', objectid + 100, 'name', name);
            """);
        return CreateReader(
            attributesColumn: "attributes",
            semanticPrimaryId: true,
            additionalFields: [new() { Name = publicIdName, Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] }]);
    }
}
